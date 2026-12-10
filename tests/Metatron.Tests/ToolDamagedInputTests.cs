using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Metatron.Tool;
using static Metatron.Tests.Fakes.InspectorCli;

namespace Metatron.Tests;

/// <summary>
/// The `metatron` inspector against damaged and foreign files, through the CLI entry point: every input ends in a
/// documented exit code and a plain message, never a stack trace. A damaged row is reported at its sequence, by
/// <c>verify</c> as an integrity problem (3) and by the reading verbs as corrupt data (8); a file that is not a
/// Metatron database is refused by every verb (6). Each damaged database is a temporary copy of a committed legacy
/// fixture, damaged with raw SQL.
/// </summary>
public sealed class ToolDamagedInputTests
{
    private const string Fixture = "legacy-unkeyed-66.db";

    // The row every damage case below alters: inside the first page of `inspect`, which lists from the start.
    private const long DamagedSequence = 2;

    // Far more than a stored value can hold (ZstdPayloadCodec.MaxPayloadLength), and far more than a test host could
    // allocate without noticing.
    private const ulong HostileDeclaredLength = 1_200_000_000;

    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    // Each damage: what is damaged, and the raw SQL that damages row DamagedSequence.
    private static readonly (string Name, string Sql)[] Damages =
    [
        ("schema_version above the Int32 range", $"UPDATE events SET schema_version = 3000000000 WHERE sequence = {DamagedSequence};"),
        ("NULL kind", LoosenEventsTable + $"UPDATE events SET kind = NULL WHERE sequence = {DamagedSequence};"),
        ("NULL stream_id", LoosenEventsTable + $"UPDATE events SET stream_id = NULL WHERE sequence = {DamagedSequence};"),
        ("NULL payload", LoosenEventsTable + $"UPDATE events SET payload = NULL WHERE sequence = {DamagedSequence};"),
        ("NULL id", LoosenEventsTable + $"UPDATE events SET id = NULL WHERE sequence = {DamagedSequence};"),
        ("occurred_at that is not a timestamp", $"UPDATE events SET occurred_at = 'garbage' WHERE sequence = {DamagedSequence};"),
        // One above the last marker a Metatron writer stores.
        ("unknown payload codec", $"UPDATE events SET payload_codec = {PayloadCodecMarker.EncryptedCompressedLabelled + 1} WHERE sequence = {DamagedSequence};"),
        (
            "zstd payload declaring 1.2 GB",
            $"UPDATE events SET payload_codec = 1, payload = X'{Convert.ToHexString(ZstdFrames.DeclaringContentSize(HostileDeclaredLength))}' WHERE sequence = {DamagedSequence};"
        ),
    ];

    // Each case: what is damaged, the raw SQL that damages it, and the exit code each verb must return. stats reads
    // only the stream ids and sizes it counts, so only a NULL stream_id stops it.
    public static TheoryData<string, string, int, int, int, int> DamagedRows()
    {
        var rows = new TheoryData<string, string, int, int, int, int>();
        foreach (var (name, sql) in Damages)
            rows.Add(name, sql, ExitCode.VerifyProblems, ExitCode.Corrupt, name == "NULL stream_id" ? ExitCode.Corrupt : ExitCode.Ok, ExitCode.Corrupt);
        return rows;
    }

    // The chain states in which the chain walk never frames the damaged row: a log written before the chain existed
    // (no chain_hash column), with and without --allow-legacy, and a damaged row in the pre-chain prefix of a log
    // that adopted the chain later.
    private const string Chainless = "a log with no hash chain";
    private const string ChainlessAllowLegacy = "a log with no hash chain, verified with --allow-legacy";
    private const string PreChainPrefix = "the pre-chain prefix of a chained log";

    public static TheoryData<string, string, string> DamagedRowsOutsideTheChain()
    {
        var rows = new TheoryData<string, string, string>();
        foreach (var chainState in new[] { Chainless, ChainlessAllowLegacy, PreChainPrefix })
        {
            foreach (var (name, sql) in Damages)
                rows.Add(chainState, name, sql);
        }

        return rows;
    }

    [Theory]
    [MemberData(nameof(DamagedRows))]
    public void A_damaged_row_gets_its_documented_exit_code_from_every_verb_and_no_stack_trace(
        string damage, string sql, int verifyExit, int inspectExit, int statsExit, int exportExit)
    {
        using var db = CopyOfLegacyFixture(Fixture);
        SqliteRaw.Exec(PlaintextFactory(db.DbFile), sql);
        var output = db.DbFile + ".ndjson";

        try
        {
            var (exit, _, stderr) = Run("verify", db.DbFile);
            exit.Should().Be(verifyExit, "verify reports a {0} as an integrity problem; stderr was: {1}", damage, stderr);
            stderr.Should().Contain($"sequence {DamagedSequence}", "the problem is reported at its row");
            ShouldShowNoStackTrace(stderr);

            (exit, _, stderr) = Run("inspect", db.DbFile);
            exit.Should().Be(inspectExit, "inspect cannot show a {0}; stderr was: {1}", damage, stderr);
            stderr.Should().Contain($"sequence {DamagedSequence}", "the failure names the damaged row");
            ShouldShowNoStackTrace(stderr);

            (exit, _, stderr) = Run("stats", db.DbFile);
            exit.Should().Be(statsExit, "stats reads only what it counts; stderr was: {0}", stderr);
            ShouldShowNoStackTrace(stderr);

            (exit, _, stderr) = Run("export", db.DbFile, "--output", output);
            exit.Should().Be(exportExit, "export cannot write a {0}; stderr was: {1}", damage, stderr);
            stderr.Should().Contain($"sequence {DamagedSequence}", "the failure names the damaged row");
            ShouldShowNoStackTrace(stderr);
            File.Exists(output).Should().BeFalse("a failed export leaves no file under the requested name");
            File.Exists(output + ".partial").Should().BeFalse("a failed export removes its partial file");
        }
        finally
        {
            File.Delete(output);
        }
    }

    [Fact]
    public void Verify_lists_a_damaged_chained_row_once_though_the_row_check_and_the_chain_walk_both_find_it()
    {
        // A NULL kind on a chained row fails the row check (every row is read as inspect reads it) and the chain walk
        // (the row cannot be framed), and both word it the same way. The report lists the row once, not twice.
        using var db = CopyOfLegacyFixture(Fixture);
        SqliteRaw.Exec(PlaintextFactory(db.DbFile), LoosenEventsTable + $"UPDATE events SET kind = NULL WHERE sequence = {DamagedSequence};");

        var (exit, _, stderr) = Run("verify", db.DbFile);

        exit.Should().Be(ExitCode.VerifyProblems, "stderr was: {0}", stderr);
        var problemLines = stderr.Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .Where(line => line.StartsWith("verify: FAIL", StringComparison.Ordinal))
            .ToList();
        problemLines.Should().ContainSingle(
            line => line.Contains($"sequence {DamagedSequence}", StringComparison.Ordinal),
            "one damaged row is one problem, however many checks find it; stderr was: {0}", stderr);
        problemLines.Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [MemberData(nameof(DamagedRowsOutsideTheChain))]
    [Trait("Category", "Release")] // 15 s on the Mac, suite of 2026-11-09
    public void Verify_reports_a_damaged_row_the_chain_walk_never_frames_as_the_reading_verbs_do(string chainState, string damage, string sql)
    {
        using var db = new TempDbPath();
        var factory = PlaintextFactory(db.DbFile);
        using (var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator()))
        {
            if (chainState == PreChainPrefix)
            {
                // Rows written before 0.14 carry no chain hash; the store anchors them as a prefix and chains the rows
                // it appends from genesis (the adoption scenario), and the fixture writes the head anchor adoption
                // would. The damaged row is one of them.
                SqliteRaw.InsertPreChainRows(factory, 2);
            }

            for (var n = 1; n <= 3; n++)
                store.Append(new EventData { StreamId = "s", Kind = "t.v1", Payload = $$"""{"n":{{n}}}""", SchemaVersion = 1 });
        }

        if (chainState != PreChainPrefix)
            RewindToPreChainSchema(factory);
        SqliteRaw.Exec(factory, sql);

        var (exit, _, stderr) = chainState == ChainlessAllowLegacy
            ? Run("verify", db.DbFile, "--allow-legacy")
            : Run("verify", db.DbFile);
        exit.Should().Be(ExitCode.VerifyProblems, "verify reports a {0} in {1}, whatever the chain holds; stderr was: {2}", damage, chainState, stderr);
        stderr.Should().Contain($"sequence {DamagedSequence}", "the problem is reported at its row");
        ShouldShowNoStackTrace(stderr);

        (exit, _, stderr) = Run("inspect", db.DbFile);
        exit.Should().Be(ExitCode.Corrupt, "the reading verbs refuse the same row verify reports; stderr was: {0}", stderr);
    }

    private const string EmptyFile = "an empty file";
    private const string NoEventsTable = "a SQLite database without an events table";
    private const string ForeignEventsTable = "a SQLite database with an events table of its own";

    [Theory]
    [InlineData(EmptyFile)]
    [InlineData(NoEventsTable)]
    [InlineData(ForeignEventsTable)]
    public void A_file_that_is_not_a_metatron_database_is_refused_by_every_verb(string file)
    {
        using var db = new TempDbPath();
        switch (file)
        {
            case EmptyFile:
                File.WriteAllBytes(db.DbFile, []);
                break;
            case NoEventsTable:
                SqliteRaw.Exec(PlaintextFactory(db.DbFile), "CREATE TABLE notes (text TEXT);");
                break;
            default:
                SqliteRaw.Exec(PlaintextFactory(db.DbFile),
                    """
                    CREATE TABLE events (sequence INTEGER PRIMARY KEY, name TEXT, at TEXT);
                    INSERT INTO events (name, at) VALUES ('launch', '2026-06-01');
                    """);
                break;
        }

        foreach (var verb in new[] { "inspect", "stats", "export", "verify" })
        {
            var (exit, stdout, stderr) = Run(verb, db.DbFile);
            exit.Should().Be(ExitCode.NotADatabase, "{0} is not a Metatron database, whatever the verb; {1} printed: {2}", file, verb, stderr);
            stderr.Should().Contain("not a Metatron database");
            stdout.Should().BeEmpty("the file is refused before a verb prints anything");
            ShouldShowNoStackTrace(stderr);
        }
    }

    [Fact]
    public void A_null_in_the_head_anchor_row_fails_verify_rather_than_crashing_it()
    {
        using var db = new TempDbPath();
        var factory = PlaintextFactory(db.DbFile);
        using (var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator()))
        {
            for (var n = 1; n <= 3; n++)
                store.Append(new EventData { StreamId = "s", Kind = "t.v1", Payload = $$"""{"n":{{n}}}""", SchemaVersion = 1 });
        }

        // chain_head is written NOT NULL; rebuilding it without the constraint is the only way to store a NULL there.
        SqliteRaw.Exec(factory,
            """
            CREATE TABLE chain_head_loose AS SELECT * FROM chain_head;
            DROP TABLE chain_head;
            ALTER TABLE chain_head_loose RENAME TO chain_head;
            UPDATE chain_head SET head_anchor = NULL;
            """);

        foreach (var head in new[] { false, true })
        {
            var (exit, _, stderr) = head ? Run("verify", db.DbFile, "--head") : Run("verify", db.DbFile);
            exit.Should().Be(ExitCode.VerifyProblems, "a damaged anchor proves nothing about the tail; stderr was: {0}", stderr);
            stderr.Should().Contain("head anchor row");
            ShouldShowNoStackTrace(stderr);
        }
    }

    [Fact]
    public void A_null_in_the_re_chain_marker_fails_verify_rather_than_crashing_it()
    {
        using var db = new TempDbPath();
        var factory = PlaintextFactory(db.DbFile);
        using (var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator()))
        {
            for (var n = 1; n <= 3; n++)
                store.Append(new EventData { StreamId = "s", Kind = "t.v1", Payload = $$"""{"n":{{n}}}""", SchemaVersion = 1 });
        }

        // chain_rechain holds a row only while a bounded re-chain is in progress, and its columns are NOT NULL; the
        // table is rebuilt without the constraints to plant a marker row with a NULL.
        SqliteRaw.Exec(factory,
            """
            CREATE TABLE chain_rechain_loose AS SELECT * FROM chain_rechain;
            DROP TABLE chain_rechain;
            ALTER TABLE chain_rechain_loose RENAME TO chain_rechain;
            INSERT INTO chain_rechain (id, break_sequence, old_predecessor_hash, new_predecessor_hash, marker)
            VALUES (1, 2, NULL, zeroblob(32), zeroblob(32));
            """);

        var (exit, _, stderr) = Run("verify", db.DbFile);
        exit.Should().Be(ExitCode.VerifyProblems, "stderr was: {0}", stderr);
        stderr.Should().Contain("re-chain marker");
        ShouldShowNoStackTrace(stderr);
    }
}
