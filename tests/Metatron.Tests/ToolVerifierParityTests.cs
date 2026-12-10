using System.Globalization;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Metatron.Tool;
using static Metatron.Tests.Fakes.InspectorCli;

namespace Metatron.Tests;

/// <summary>
/// The inspector and the store each implement the chain walk (ADR-0017) and the head-anchor check (ADR-0025): the
/// inspector over raw SQL, because it must read any schema age without running migrations. This holds the two copies
/// to one answer: over the same tampered database, `metatron verify` and <see cref="SqliteEventStore.VerifyIntegrity(long, long)"/>
/// agree on whether the log is valid and on the first sequence where it is not, keyed and unkeyed.
/// </summary>
public sealed class ToolVerifierParityTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private const int EventCount = 6;

    // Each tampering, as raw SQL over a 6-event log (sequences 1 to 6), written outside the store.
    private static readonly Dictionary<string, string> Tamperings = new(StringComparer.Ordinal)
    {
        ["nothing"] = "",
        ["an edited payload"] = """UPDATE events SET payload = '{"n":99}' WHERE sequence = 3;""",
        ["a deleted middle row"] = "DELETE FROM events WHERE sequence = 3;",
        ["a truncated tail"] = "DELETE FROM events WHERE sequence >= 5;",
        ["a removed head anchor"] = "DELETE FROM chain_head;",
        ["a rolled-back head anchor"] = "UPDATE chain_head SET head_sequence = 5;",
        ["a stripped chain hash after chained rows"] = "UPDATE events SET chain_hash = NULL WHERE sequence = 4;",
        ["an edited timestamp"] = "UPDATE events SET occurred_at = 'garbage' WHERE sequence = 3;",
        ["a schema_version above the Int32 range"] = "UPDATE events SET schema_version = 3000000000 WHERE sequence = 2;",
        ["a NULL kind"] = LoosenEventsTable + "UPDATE events SET kind = NULL WHERE sequence = 2;",
    };

    public static TheoryData<string, bool> Cases()
    {
        var cases = new TheoryData<string, bool>();
        foreach (var tampering in Tamperings.Keys)
        {
            cases.Add(tampering, false);
            cases.Add(tampering, true);
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void The_inspector_and_the_store_agree_on_the_verdict_and_the_first_bad_row(string tampering, bool keyed)
    {
        using var db = new TempDbPath();
        var factory = PlaintextFactory(db.DbFile);
        var keyProvider = keyed ? new InMemoryKeyProvider() : null;
        using (var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: keyProvider))
        {
            for (var n = 1; n <= EventCount; n++)
                store.Append(new EventData { StreamId = "s", Kind = "t.v1", Payload = $$"""{"n":{{n}}}""", SchemaVersion = 1 });
        }

        if (Tamperings[tampering] is { Length: > 0 } sql)
            SqliteRaw.Exec(factory, sql);

        // The inspector first: opening a store is the one step here that could write, so it comes after.
        var (toolExit, toolFirstDivergence, toolStderr) = RunInspectorVerify(db.DbFile, keyProvider);

        IntegrityReport report;
        using (var store = new SqliteEventStore(PlaintextFactory(db.DbFile), new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: keyProvider))
            report = store.VerifyIntegrity();

        toolExit.Should().Be(report.IsValid ? ExitCode.Ok : ExitCode.VerifyProblems,
            "after {0}, the store says {1} ({2}) and the inspector must agree; the inspector printed: {3}",
            tampering, report.IsValid ? "valid" : "invalid", report.Failure, toolStderr);
        toolFirstDivergence.Should().Be(report.FirstDivergenceSequence,
            "after {0}, both verifiers must name the same first bad row; the inspector printed: {1}", tampering, toolStderr);
        ShouldShowNoStackTrace(toolStderr);
    }

    // Runs `metatron verify` with the store's chain key, if any, and reads the first divergence it reports.
    private static (int Exit, long? FirstDivergence, string Stderr) RunInspectorVerify(string dbFile, InMemoryKeyProvider? keyProvider)
    {
        if (keyProvider is null)
            return Parse(Run("verify", dbFile));

        using var chainKey = new UniqueEnvironmentVariable(Convert.ToHexString(keyProvider.GetOrCreateKey(SqliteEventStore.ChainKeyName)));
        return Parse(Run("verify", dbFile, "--chain-key-env", chainKey.Name));

        static (int, long?, string) Parse((int Exit, string Stdout, string Stderr) run)
        {
            const string marker = "verify: first divergence at sequence ";
            var line = run.Stderr.Split('\n').Select(text => text.TrimEnd('\r')).FirstOrDefault(text => text.StartsWith(marker, StringComparison.Ordinal));
            return (run.Exit, line is null ? null : long.Parse(line[marker.Length..], CultureInfo.InvariantCulture), run.Stderr);
        }
    }
}
