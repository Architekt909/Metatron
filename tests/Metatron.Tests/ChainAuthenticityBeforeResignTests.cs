using System.Globalization;
using System.Security.Cryptography;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Metatron.Tool;
using static Metatron.Tests.RollingRewrite;

namespace Metatron.Tests;

/// <summary>
/// The chain's authenticity before a store signs it again. A keyed store opening a log seeds no head anchor over it;
/// RewritePayload, TruncateBelow and RewritePayloads verify the links they re-sign and refuse with
/// <see cref="StoreChainMismatchException"/> naming RechainLog when one does not verify; a row with no chain hash fails
/// both verifiers on a keyed log; and a writable open refuses a schema newer than this release, one it finds at open
/// before it fetches a key or changes the journal mode. Every refusal claims only what held on its own road. Changes "outside the store" are raw SQL through <see cref="SqliteRaw"/> on a second
/// connection. The schema versions and exit codes are read from <see cref="SqliteEventStore.MigrationScripts"/>,
/// <see cref="SqliteEventStore.HeadAnchorMigrationVersion"/> and <see cref="ExitCode"/>.
/// </summary>
public sealed class ChainAuthenticityBeforeResignTests
{
    // The keyed log of facts 4, 5, 6 and 18: LoggedEvents events, with the payloads of rows FirstChanged to LastChanged
    // rewritten outside the store.
    private const int LoggedEvents = 100;
    private const int FirstChanged = 10;
    private const int LastChanged = 49;

    // The rolling-rewrite log of facts 7 to 9.
    private const int RollingEvents = 20;

    private static readonly DateTimeOffset Origin = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    // A keyed store over the file; InMemoryKeyProvider derives the same "metatron-chain" key on every call.
    private static SqliteEventStore OpenStore(SqliteConnectionFactory factory, bool keyed) =>
        new(factory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: keyed ? new InMemoryKeyProvider() : null);

    // The hex form of that key, as the inspector's --chain-key-env reads it.
    private static string ChainKeyHex() => Convert.ToHexString(new InMemoryKeyProvider().GetOrCreateKey(SqliteEventStore.ChainKeyName));

    private static long Scalar(SqliteConnectionFactory factory, string sql)
    {
        using var connection = factory.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // The number of anchor rows: 0 or 1, since the table's CHECK allows only id 1.
    private static long AnchorRows(SqliteConnectionFactory factory) => Scalar(factory, "SELECT COUNT(*) FROM chain_head;");

    // A refusal of a link that does not verify (token L): it names the store, the row whose link failed, and the head.
    private static void ShouldBeLinkRefusal(StoreChainMismatchException refusal, string storePath, long divergentSequence, long head)
    {
        refusal.StorePath.Should().Be(storePath);
        refusal.Message.Should().Contain(storePath);
        refusal.Message.Should().MatchRegex($@"\bsequence {divergentSequence}\b");
        refusal.NewestSequence.Should().Be(head);
    }

    // Facts 4, 5, 6 and 18: a keyed log whose payloads in rows FirstChanged to LastChanged were rewritten outside the store.
    private static RollingRewriteDb KeyedLogWithPayloadsChangedOutsideTheStore()
    {
        var db = new RollingRewriteDb(chainKey: new InMemoryKeyProvider());
        db.Store.Append(Enumerable.Range(1, LoggedEvents).Select(i => Data($"s{i % 3}", i)).ToList());
        // Each changed row gets a payload that names its own sequence; the chain hashes stay as the store wrote them.
        SqliteRaw.Exec(db.Factory,
            $"UPDATE events SET payload = '{{\"changed\":' || sequence || '}}' WHERE sequence BETWEEN {FirstChanged} AND {LastChanged};");
        return db;
    }

    // Facts 8 and 9: a keyed log of RollingEvents events with a bounded re-chain stopped after two windows, so a re-chain
    // marker records a break. Returns the break's sequence.
    private static long KeyedLogWithPausedReChain(RollingRewriteDb db)
    {
        Seed(db.Store, RollingEvents);
        StopAfter(db.Store, [new(4, Shaped(4))], Rows(3), windows: 2);
        var breakSequence = BreakSequence(db.Factory);
        breakSequence.Should().NotBeNull("precondition: the stopped re-chain left its marker");
        ShouldVerify(db.Store, "precondition: the log with a re-chain in progress verifies");
        return breakSequence!.Value;
    }

    // The marker's MAC recomputed as the unkeyed SHA-256, which anyone can compute, over the marker's own fields.
    private static void ForgeUnkeyedMarker(SqliteConnectionFactory factory)
    {
        using var connection = factory.Open();
        long breakSequence;
        byte[] oldHash, newHash;
        using (var read = connection.CreateCommand())
        {
            // The single marker row's break and its two recorded predecessor hashes.
            read.CommandText = "SELECT break_sequence, old_predecessor_hash, new_predecessor_hash FROM chain_rechain WHERE id = 1;";
            using var reader = read.ExecuteReader();
            reader.Read().Should().BeTrue("precondition: a marker row exists");
            breakSequence = reader.GetInt64(0);
            oldHash = reader.GetFieldValue<byte[]>(1);
            newHash = reader.GetFieldValue<byte[]>(2);
        }

        using var write = connection.CreateCommand();
        // Replaces only the MAC of the marker row.
        write.CommandText = "UPDATE chain_rechain SET marker = $marker WHERE id = 1;";
        write.Parameters.AddWithValue("$marker", ChainHash.ComputeRechainMarker(key: null, breakSequence, oldHash, newHash));
        write.ExecuteNonQuery();
    }

    // Facts 11 and 12: ten events, the rows below 6 truncated through the store, then a row with no chain hash inserted
    // outside the store at the freed sequence 3, a copy of row 6's columns under a new id.
    private static void UnsignedRowAtAFreedSequence(RollingRewriteDb db)
    {
        db.Store.Append(Enumerable.Range(1, 10).Select(i => Data("s", i)).ToList());
        db.Store.Maintenance.TruncateBelow(keepFromSequence: 6, coveredThroughSequence: 5);
        // chain_hash and idempotency_key are left out, so both stay NULL.
        SqliteRaw.Exec(db.Factory,
            """
            INSERT INTO events (sequence, id, occurred_at, stream_id, kind, payload, schema_version, payload_codec,
                                correlation_id, causation_id, metadata)
            SELECT 3, 'outside-3', occurred_at, stream_id, kind, payload, schema_version, payload_codec,
                   correlation_id, causation_id, metadata
            FROM events WHERE sequence = 6;
            """);
    }

    // Facts 13, 14 and 17: options for a plaintext file the test can change with raw SQL.
    private static SqliteDatabaseOptions Writable(string dbFile, SqliteJournalMode journal = SqliteJournalMode.Wal) =>
        new() { DataSource = dbFile, Pooling = false, AllowUnencryptedAtRest = true, JournalMode = journal };

    // A read-only connection reads the file as it is: it applies no journal mode and runs no migration.
    private static SqliteConnectionFactory ReadOnlyFactory(string dbFile) =>
        new(new SqliteDatabaseOptions { DataSource = dbFile, Pooling = false, AllowUnencryptedAtRest = true, ReadOnly = true });

    // A three-event unkeyed log whose user_version is then set to `version`, with the -wal folded into the file.
    private static void WriteLogAtSchemaVersion(string dbFile, int version, SqliteJournalMode journal = SqliteJournalMode.Wal)
    {
        var factory = new SqliteConnectionFactory(Writable(dbFile, journal));
        using (var writer = OpenStore(factory, keyed: false))
        {
            for (var i = 1; i <= 3; i++)
                writer.Append(Data("s", i));
        }

        // The checkpoint (a no-op outside WAL mode) moves the version write into the database file and empties the -wal.
        SqliteRaw.Exec(factory, $"PRAGMA user_version = {version}; PRAGMA wal_checkpoint(TRUNCATE);");
    }

    private static string FileHash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public void R01_a_keyed_log_rewound_below_the_anchor_migration_with_its_tail_cut_gets_no_anchor_at_open()
    {
        using var path = new TempDbPath();
        VerifyHeadTests.SeedFiveEventsAndRewindToPreAnchor(path.DbFile, new InMemoryKeyProvider());
        var factory = InspectorCli.PlaintextFactory(path.DbFile);
        const long keptHead = 3;
        // The tail cut: rows 4 and 5 go.
        SqliteRaw.Exec(factory, $"DELETE FROM events WHERE sequence > {keptHead};");

        using var store = OpenStore(factory, keyed: true);

        SqliteRaw.TableExists(factory, "chain_head").Should().BeTrue("the open re-ran the anchor migration");
        AnchorRows(factory).Should().Be(0, "a keyed store seeds no anchor over rows it did not sign");
        var head = store.VerifyHead();
        head.Status.Should().Be(HeadIntegrityStatus.NoAnchor);
        head.Failure.Should().Contain($"Head anchor missing on a non-empty log (head sequence {keptHead})").And.Contain("RechainLog");
        store.VerifyIntegrity().IsValid.Should().BeFalse("a cut tail with no anchor cannot be called intact");

        var append = () => store.Append(Data("s", 6));
        append.Should().Throw<StoreChainMismatchException>().WithMessage("*RechainLog*");

        store.Maintenance.RechainLog();
        store.VerifyHead().Status.Should().Be(HeadIntegrityStatus.Intact, "RechainLog anchors the log as it stands");
        store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(true, 0, HeadIntegrityStatus.NoAnchor)]
    [InlineData(false, -1, HeadIntegrityStatus.Intact)]
    public void R01b_only_an_unkeyed_log_rewound_below_the_anchor_migration_is_anchored_at_open(
        bool keyed, int rewoundFromAnchorMigration, HeadIntegrityStatus expected)
    {
        using var path = new TempDbPath();
        VerifyHeadTests.SeedFiveEventsAndRewindToPreAnchor(path.DbFile, keyed ? new InMemoryKeyProvider() : null);
        var factory = InspectorCli.PlaintextFactory(path.DbFile);
        // The tail cut: rows 4 and 5 go.
        SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence > 3;");
        // The rewind left the schema of the migration below the anchor's; the public migrator puts back the real scripts
        // up to the chosen version, with no anchor seed.
        var rewoundTo = SqliteEventStore.HeadAnchorMigrationVersion + rewoundFromAnchorMigration;
        using (var connection = factory.Open())
            SqliteMigrator.Migrate(connection, SqliteEventStore.MigrationScripts.Take(rewoundTo).ToList());
        SqliteRaw.ReadUserVersion(factory).Should().Be(rewoundTo, "precondition");

        using var store = OpenStore(factory, keyed);

        store.VerifyHead().Status.Should().Be(expected);
    }

    [Fact]
    public void R02_a_keyed_log_with_every_chain_hash_stripped_gets_no_anchor_and_fails_at_its_first_row()
    {
        using var path = new TempDbPath();
        VerifyHeadTests.SeedFiveEventsAndRewindToPreAnchor(path.DbFile, new InMemoryKeyProvider());
        var factory = InspectorCli.PlaintextFactory(path.DbFile);
        // Every row loses its chain hash; the rewind already dropped chain_head.
        SqliteRaw.Exec(factory, "UPDATE events SET chain_hash = NULL;");

        using var store = OpenStore(factory, keyed: true);

        AnchorRows(factory).Should().Be(0, "a keyed store seeds no anchor over rows it did not sign");
        var report = store.VerifyIntegrity();
        report.IsValid.Should().BeFalse("on a keyed log a row with no chain hash is never a legal pre-chain row");
        report.FirstDivergenceSequence.Should().Be(1);
        report.Failure.Should().Contain("Row 1 has no chain hash").And.Contain("keyed").And.Contain("RechainLog");
    }

    [Theory]
    [InlineData("legacy-unkeyed-66.db", false)]
    [InlineData("legacy-keyed-66.db", false)]
    [InlineData("legacy-keyed-66.db", true)]
    public void R03_the_inspector_fails_a_log_with_no_anchor_table_cut_at_the_tail(string fixture, bool withChainKey)
    {
        using var db = InspectorCli.CopyOfLegacyFixture(fixture);
        var factory = InspectorCli.PlaintextFactory(db.DbFile);
        // The newest sequence, before the two newest rows go.
        var head = Scalar(factory, "SELECT MAX(sequence) FROM events;") - 2;
        SqliteRaw.Exec(factory, $"DELETE FROM events WHERE sequence > {head};");
        using var chainKey = new UniqueEnvironmentVariable(ChainKeyHex());
        var args = new List<string> { "verify", db.DbFile };
        if (withChainKey)
            args.AddRange(["--chain-key-env", chainKey.Name]);

        var (exit, _, stderr) = InspectorCli.Run([.. args]);

        exit.Should().Be(ExitCode.VerifyProblems, "stderr was: {0}", stderr);
        stderr.Should().Contain($"Head anchor missing on a non-empty log (head sequence {head})");
    }

    [Fact]
    public void R03b_the_inspector_keeps_the_chain_absent_verdict_for_a_log_with_no_chain_column()
    {
        using var path = new TempDbPath();
        InspectorCli.RewindToPreChainSchema(InspectorCli.SeedStore(path.DbFile, 3));

        var (exit, _, stderr) = InspectorCli.Run("verify", path.DbFile);

        exit.Should().Be(ExitCode.ChainAbsent, "stderr was: {0}", stderr);
    }

    [Fact]
    public void R04_a_rewrite_and_a_truncation_refuse_rows_changed_outside_the_store_and_change_nothing()
    {
        using var db = KeyedLogWithPayloadsChangedOutsideTheStore();
        var before = SqliteRaw.LogicalStateChecksum(db.Factory);
        const long rewriteAt = 30;

        var rewrite = () => db.Store.Maintenance.RewritePayload(rewriteAt, """{"rewritten":true}""");
        ShouldBeLinkRefusal(rewrite.Should().Throw<StoreChainMismatchException>().Which, db.DbFile, rewriteAt, LoggedEvents);
        SqliteRaw.LogicalStateChecksum(db.Factory).Should().Be(before, "a refused rewrite changes nothing");

        var truncate = () => db.Store.Maintenance.TruncateBelow(keepFromSequence: 5, coveredThroughSequence: 4);
        ShouldBeLinkRefusal(truncate.Should().Throw<StoreChainMismatchException>().Which, db.DbFile, FirstChanged, LoggedEvents);
        SqliteRaw.LogicalStateChecksum(db.Factory).Should().Be(before, "a refused truncation changes nothing");
    }

    [Theory]
    [InlineData(LastChanged + 1, false)]
    [InlineData(LastChanged, true)]
    public void R05_a_rewrite_verifies_the_rows_from_the_one_it_rewrites_to_the_head(long rewriteAt, bool refused)
    {
        using var db = KeyedLogWithPayloadsChangedOutsideTheStore();
        var before = SqliteRaw.LogicalStateChecksum(db.Factory);

        var rewrite = () => db.Store.Maintenance.RewritePayload(rewriteAt, """{"rewritten":true}""");

        if (refused)
        {
            ShouldBeLinkRefusal(rewrite.Should().Throw<StoreChainMismatchException>().Which, db.DbFile, rewriteAt, LoggedEvents);
            SqliteRaw.LogicalStateChecksum(db.Factory).Should().Be(before, "a refused rewrite changes nothing");
        }
        else
        {
            rewrite.Should().NotThrow("every row from the rewritten one to the head verifies");
            db.Store.VerifyIntegrity().FirstDivergenceSequence.Should().Be(FirstChanged, "the changed rows below it stay reported");
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(LastChanged + 1, false)]
    [InlineData(LastChanged, true)]
    public void R05b_a_truncation_verifies_the_rows_it_keeps_but_not_the_rows_it_erases(long keep, bool refused)
    {
        using var db = KeyedLogWithPayloadsChangedOutsideTheStore();
        var before = SqliteRaw.LogicalStateChecksum(db.Factory);

        var truncate = () => db.Store.Maintenance.TruncateBelow(keepFromSequence: keep, coveredThroughSequence: keep - 1);

        if (refused)
        {
            ShouldBeLinkRefusal(truncate.Should().Throw<StoreChainMismatchException>().Which, db.DbFile, keep, LoggedEvents);
            SqliteRaw.LogicalStateChecksum(db.Factory).Should().Be(before, "a refused truncation changes nothing");
        }
        else
        {
            truncate.Should().NotThrow().Which.Should().Be(keep - 1, "it erases every row below keep");
            if (keep > LastChanged)
                db.Store.VerifyIntegrity().IsValid.Should().BeTrue("every changed row was erased");
        }
    }

    [Fact]
    public void R06_after_the_refusals_both_verifiers_still_report_the_change()
    {
        using var db = KeyedLogWithPayloadsChangedOutsideTheStore();
        // The two calls' outcomes are not asserted here; this fact reads the log after them.
        _ = Record.Exception(() => db.Store.Maintenance.RewritePayload(30, """{"rewritten":true}"""));
        _ = Record.Exception(() => db.Store.Maintenance.TruncateBelow(keepFromSequence: 5, coveredThroughSequence: 4));

        db.Store.VerifyIntegrity().FirstDivergenceSequence.Should().Be(FirstChanged);

        db.Store.Dispose();
        using var chainKey = new UniqueEnvironmentVariable(ChainKeyHex());
        var (exit, _, stderr) = InspectorCli.Run("verify", db.DbFile, "--chain-key-env", chainKey.Name);
        exit.Should().Be(ExitCode.VerifyProblems, "stderr was: {0}", stderr);
    }

    [Fact]
    public void R07_a_bounded_rewrite_refuses_a_row_changed_outside_the_store_and_writes_nothing()
    {
        using var db = new RollingRewriteDb(chainKey: new InMemoryKeyProvider());
        Seed(db.Store, RollingEvents);
        const long changed = 12;
        // The payload of one row changes; its chain hash stays as the store wrote it.
        SqliteRaw.Exec(db.Factory, $"UPDATE events SET payload = '{{\"n\":666}}' WHERE sequence = {changed};");
        var before = SqliteRaw.LogicalStateChecksum(db.Factory);

        var rewrite = () => db.Store.Maintenance.RewritePayloads([new(changed, Shaped(changed))], Rows(RollingEvents));

        ShouldBeLinkRefusal(rewrite.Should().Throw<StoreChainMismatchException>().Which, db.DbFile, changed, RollingEvents);
        BreakSequence(db.Factory).Should().BeNull("the refused window left no marker");
        SqliteRaw.LogicalStateChecksum(db.Factory).Should().Be(before, "the refused window rolled back whole");
    }

    [Theory]
    [InlineData(1, 5, true)]
    [InlineData(0, 0, true)]
    [InlineData(-3, 5, false)]
    public void R08_a_rewrite_over_a_paused_re_chain_verifies_from_the_break(int changedFromBreak, int rewriteFromBreak, bool refused)
    {
        using var db = new RollingRewriteDb(chainKey: new InMemoryKeyProvider());
        var breakSequence = KeyedLogWithPausedReChain(db);
        var changed = breakSequence + changedFromBreak;
        var rewriteAt = breakSequence + rewriteFromBreak;
        // The payload of one row changes; its chain hash stays as the store wrote it.
        SqliteRaw.Exec(db.Factory, $"UPDATE events SET payload = '{{\"n\":666}}' WHERE sequence = {changed};");
        var before = SqliteRaw.LogicalStateChecksum(db.Factory);

        var rewrite = () => db.Store.Maintenance.RewritePayload(rewriteAt, Shaped(rewriteAt));

        if (refused)
        {
            ShouldBeLinkRefusal(rewrite.Should().Throw<StoreChainMismatchException>().Which, db.DbFile, changed, RollingEvents);
            SqliteRaw.LogicalStateChecksum(db.Factory).Should().Be(before, "a refused rewrite changes nothing");
        }
        else
        {
            rewrite.Should().NotThrow("the re-sign starts at the break, above the changed row");
            db.Store.VerifyIntegrity().FirstDivergenceSequence.Should().Be(changed, "the change below the break stays reported");
        }
    }

    [Fact]
    public void R09_a_rewrite_over_a_forged_re_chain_marker_is_refused_and_changes_nothing()
    {
        using var db = new RollingRewriteDb(chainKey: new InMemoryKeyProvider());
        var breakSequence = KeyedLogWithPausedReChain(db);
        ForgeUnkeyedMarker(db.Factory);
        var before = SqliteRaw.LogicalStateChecksum(db.Factory);
        var rewriteAt = breakSequence + 5;

        var rewrite = () => db.Store.Maintenance.RewritePayload(rewriteAt, Shaped(rewriteAt));

        rewrite.Should().Throw<StoreChainMismatchException>();
        SqliteRaw.LogicalStateChecksum(db.Factory).Should().Be(before, "a refused rewrite changes nothing");
    }

    [Fact]
    public void R10_an_unkeyed_rewrite_refuses_a_row_whose_codec_was_changed_outside_the_store()
    {
        using var db = new RollingRewriteDb(codec: new ZstdPayloadCodec());
        db.Store.Append(Data("s", 1));
        // Above the store's compression threshold, so the row is stored compressed under the zstd codec's id.
        db.Store.Append(new EventData { StreamId = "s", Kind = "test.n.v1", Payload = $$"""{"pad":"{{new string('x', 256)}}"}""", SchemaVersion = 3 });
        // Codec id 99 is not an encryption codec, so the encoder accepts it; the row's chain link covers the codec.
        SqliteRaw.SetPayloadCodec(db.Factory, 2, 99);
        var before = SqliteRaw.LogicalStateChecksum(db.Factory);

        var rewrite = () => db.Store.Maintenance.RewritePayload(2, "\"custom-new\"");

        rewrite.Should().Throw<StoreChainMismatchException>();
        SqliteRaw.LogicalStateChecksum(db.Factory).Should().Be(before, "a refused rewrite changes nothing");
    }

    [Fact]
    public void R11_a_keyed_log_reports_a_row_with_no_chain_hash_at_a_freed_sequence_until_a_truncation_erases_it()
    {
        using var db = new RollingRewriteDb(chainKey: new InMemoryKeyProvider());
        UnsignedRowAtAFreedSequence(db);

        var report = db.Store.VerifyIntegrity();
        report.IsValid.Should().BeFalse("on a keyed log a row with no chain hash is never a legal pre-chain row");
        report.FirstDivergenceSequence.Should().Be(3);
        report.Failure.Should().Contain("Row 3 has no chain hash").And.Contain("keyed").And.Contain("RechainLog");

        db.Store.Maintenance.TruncateBelow(keepFromSequence: 4, coveredThroughSequence: 3).Should().Be(1);
        db.Store.VerifyIntegrity().IsValid.Should().BeTrue("the truncation erased the unsigned row");
    }

    [Fact]
    public void R11b_an_unkeyed_log_still_counts_a_row_with_no_chain_hash_below_its_chained_rows_as_pre_chain()
    {
        using var db = new RollingRewriteDb();
        UnsignedRowAtAFreedSequence(db);

        var report = db.Store.VerifyIntegrity();

        report.IsValid.Should().BeTrue($"an unkeyed log keeps its pre-chain prefix (failure: {report.Failure})");
        report.PreChainCount.Should().Be(1);
    }

    [Fact]
    public void R12_the_inspector_fails_a_keyed_log_with_an_unsigned_row_with_the_key_and_asks_for_the_key_without_it()
    {
        using var db = new RollingRewriteDb(chainKey: new InMemoryKeyProvider());
        UnsignedRowAtAFreedSequence(db);
        db.Store.Dispose();
        using var chainKey = new UniqueEnvironmentVariable(ChainKeyHex());

        var (keyedExit, _, keyedErr) = InspectorCli.Run("verify", db.DbFile, "--chain-key-env", chainKey.Name);
        keyedExit.Should().Be(ExitCode.VerifyProblems, "stderr was: {0}", keyedErr);
        keyedErr.Should().Contain("Row 3 has no chain hash").And.Contain("keyed").And.Contain("RechainLog");

        var (keylessExit, _, keylessErr) = InspectorCli.Run("verify", db.DbFile);
        keylessExit.Should().Be(ExitCode.ChainKeyNeeded, "stderr was: {0}", keylessErr);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void R13_a_writable_open_takes_every_schema_up_to_this_release_and_refuses_a_newer_one(int fromSupported)
    {
        using var path = new TempDbPath();
        var supported = SqliteEventStore.MigrationScripts.Count;
        var found = supported + fromSupported;
        if (fromSupported < 0)
        {
            // An older schema made by the real scripts, short of the last ones.
            using var connection = new SqliteConnectionFactory(Writable(path.DbFile)).Open();
            SqliteMigrator.Migrate(connection, SqliteEventStore.MigrationScripts.Take(found).ToList());
        }
        else
        {
            WriteLogAtSchemaVersion(path.DbFile, found);
        }

        var vault = new LookupVault();
        var open = () => new SqliteEventStore(
            new SqliteConnectionFactory(Writable(path.DbFile)), new ManualClock(Origin), new MonotonicIdGenerator(),
            chainKeyProvider: vault.Provider());

        if (found > supported)
        {
            var refusal = open.Should().Throw<StoreSchemaVersionException>().Which;
            refusal.StorePath.Should().Be(path.DbFile);
            refusal.FoundVersion.Should().Be(found);
            refusal.SupportedVersion.Should().Be(supported);
            refusal.Message.Should().Contain(path.DbFile).And.Contain("newer");
        }
        else
        {
            open.Should().NotThrow().Which.Dispose();
            SqliteRaw.ReadUserVersion(ReadOnlyFactory(path.DbFile)).Should().Be(supported, "an older schema is migrated");
        }
    }

    [Theory]
    [InlineData(SqliteJournalMode.Wal, "wal")]
    [InlineData(SqliteJournalMode.Delete, "delete")]
    public void R14_a_refused_newer_schema_open_fetches_no_key_and_leaves_the_file_and_its_journal_mode_as_they_were(
        SqliteJournalMode journal, string journalModeName)
    {
        using var path = new TempDbPath();
        var newer = SqliteEventStore.MigrationScripts.Count + 1;
        WriteLogAtSchemaVersion(path.DbFile, newer, journal);
        var before = FileHash(path.DbFile);
        var vault = new LookupVault();
        var mintsBefore = vault.Mints;

        // The opener asks for the default journal mode, WAL, whatever mode the file keeps.
        var open = () => new SqliteEventStore(
            new SqliteConnectionFactory(Writable(path.DbFile)), new ManualClock(Origin), new MonotonicIdGenerator(),
            chainKeyProvider: vault.Provider());

        open.Should().Throw<StoreSchemaVersionException>();
        FileHash(path.DbFile).Should().Be(before, "the refused open wrote nothing to the database file");
        vault.Mints.Should().Be(mintsBefore, "the refused open fetched no key");
        var readOnly = ReadOnlyFactory(path.DbFile);
        SqliteRaw.ReadUserVersion(readOnly).Should().Be(newer);
        SqliteRaw.PragmaText(readOnly, "PRAGMA journal_mode;").Should().BeEquivalentTo(journalModeName, "the journal mode was not changed");
    }

    [Fact]
    public void R15_a_newer_schema_written_while_the_migrator_waits_for_its_lock_is_refused_under_the_lock()
    {
        using var path = new TempDbPath();
        var supported = SqliteEventStore.MigrationScripts.Count;
        var older = supported - 1;
        var newer = supported + 1;
        using (var connection = new SqliteConnectionFactory(Writable(path.DbFile)).Open())
            SqliteMigrator.Migrate(connection, SqliteEventStore.MigrationScripts.Take(older).ToList());

        // The seam's first call is the factory's read at open and its second the migrator's unlocked read. Between that
        // read and the one under the migrator's write lock, another writer moves the file to a newer schema.
        var otherWriter = new SqliteConnectionFactory(Writable(path.DbFile));
        var passed = new List<int>();
        var options = new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            SchemaVersionCheckedForTests = version =>
            {
                passed.Add(version);
                if (passed.Count == 2)
                    SqliteRaw.Exec(otherWriter, $"PRAGMA user_version = {newer};");
            },
        };

        var open = () => OpenStore(new SqliteConnectionFactory(options), keyed: false);

        var refusal = open.Should().Throw<StoreSchemaVersionException>().Which;
        refusal.FoundVersion.Should().Be(newer);
        refusal.SupportedVersion.Should().Be(supported);
        passed.Should().Equal([older, older], "the two reads before the lock passed, and the read under the lock refused");
        SqliteRaw.ReadUserVersion(ReadOnlyFactory(path.DbFile)).Should().Be(newer, "the refused migration rolled back and applied nothing");
    }

    [Fact]
    public void R19_an_exclusive_open_refuses_a_newer_schema_and_releases_the_file_so_an_exclusive_open_at_this_release_appends()
    {
        using var path = new TempDbPath();
        var supported = SqliteEventStore.MigrationScripts.Count;
        var newer = supported + 1;
        WriteLogAtSchemaVersion(path.DbFile, newer);
        var before = FileHash(path.DbFile);

        // The network-share profile (a rollback journal and Exclusive locking) with the default connection pooling, over a
        // log kept in WAL. Exclusive locking holds the lock it takes at the first read until the connection closes.
        var exclusive = new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            AllowUnencryptedAtRest = true,
            JournalMode = SqliteJournalMode.Truncate,
            LockingMode = SqliteLockingMode.Exclusive,
        };

        var refused = () => OpenStore(new SqliteConnectionFactory(exclusive), keyed: false);

        var refusal = refused.Should().Throw<StoreSchemaVersionException>().Which;
        refusal.FoundVersion.Should().Be(newer);
        refusal.SupportedVersion.Should().Be(supported);
        FileHash(path.DbFile).Should().Be(before, "the refused open wrote nothing to the database file, its journal mode included");

        // A writer on a connection of its own takes the write lock: the refused open holds no lock on the file. It keeps
        // the file's own journal mode, WAL, so it changes nothing the assertions below read but the version it sets.
        var release = () => SqliteRaw.Exec(new SqliteConnectionFactory(Writable(path.DbFile)), $"PRAGMA user_version = {supported};");
        release.Should().NotThrow("the refused open released the file when it was refused");
        var readOnly = ReadOnlyFactory(path.DbFile);
        SqliteRaw.ReadUserVersion(readOnly).Should().Be(supported);
        SqliteRaw.PragmaText(readOnly, "PRAGMA journal_mode;").Should().BeEquivalentTo("wal", "the refused open did not change the journal mode");

        // Its own id prefix: the three events already stored took the generator's first ids.
        using var store = new SqliteEventStore(new SqliteConnectionFactory(exclusive), new ManualClock(Origin), new MonotonicIdGenerator("r19-"));
        store.Append(Data("s", 4));
        store.ReadFrom(0).Select(e => e.Payload).Should().Equal(Enumerable.Range(1, 4).Select(i => Data("s", i).Payload));
    }

    [Fact]
    public void R16_the_public_migrator_returns_quietly_on_a_database_newer_than_its_scripts()
    {
        using var path = new TempDbPath();
        string[] appMigrations = ["CREATE TABLE app_items (id INTEGER PRIMARY KEY, name TEXT NOT NULL);"];
        var newer = appMigrations.Length + 1;
        var factory = InspectorCli.PlaintextFactory(path.DbFile);
        SqliteRaw.Exec(factory, $"{appMigrations[0]} PRAGMA user_version = {newer};");

        using (var connection = factory.Open())
        {
            var migrate = () => SqliteMigrator.Migrate(connection, appMigrations);
            migrate.Should().NotThrow("a database that is not a store keeps the public migrator's quiet return");
        }

        SqliteRaw.ReadUserVersion(factory).Should().Be(newer);
    }

    [Fact]
    public async Task R17_a_re_key_of_a_newer_source_says_it_is_newer()
    {
        using var source = new TempDbPath();
        using var target = new TempDbPath();
        WriteLogAtSchemaVersion(source.DbFile, SqliteEventStore.MigrationScripts.Count + 1);

        var rekey = () => SqliteEventStore.RekeyAsync(
            new SqliteRekeyRequest { Source = Writable(source.DbFile), Target = Writable(target.DbFile) },
            new ManualClock(Origin), new MonotonicIdGenerator());

        var abort = (await rekey.Should().ThrowAsync<LedgerRekeyAbortedException>()).Which;
        abort.Reason.Should().Be(RekeyAbortReason.SourceUnopenable);
        abort.Message.Should().Contain("newer");
        abort.InnerException.Should().BeOfType<StoreSchemaVersionException>();
    }

    [Fact]
    public async Task R17b_a_re_key_refuses_a_keyed_source_with_no_anchor_and_names_RechainLog()
    {
        using var source = InspectorCli.CopyOfLegacyFixture("legacy-keyed-66.db");
        using var target = new TempDbPath();
        // One keyed writable open before the re-key.
        OpenStore(InspectorCli.PlaintextFactory(source.DbFile), keyed: true).Dispose();

        var rekey = () => SqliteEventStore.RekeyAsync(
            new SqliteRekeyRequest
            {
                Source = Writable(source.DbFile),
                CurrentChainKeyProvider = new InMemoryKeyProvider(),
                Target = Writable(target.DbFile),
                NewChainKeyProvider = new TestKeyVault("new").NonRevocable(),
            },
            new ManualClock(Origin), new MonotonicIdGenerator());

        var abort = (await rekey.Should().ThrowAsync<LedgerRekeyAbortedException>()).Which;
        abort.Reason.Should().Be(RekeyAbortReason.SourceIntegrityFailed);
        abort.Message.Should().Contain("RechainLog").And.NotContain("launder");
    }

    [Fact]
    public void R18_a_link_refusal_names_RechainLog_and_retry_on_the_single_and_the_bounded_rewrite()
    {
        using (var db = KeyedLogWithPayloadsChangedOutsideTheStore())
        {
            var rewrite = () => db.Store.Maintenance.RewritePayload(30, """{"rewritten":true}""");
            rewrite.Should().Throw<StoreChainMismatchException>().Which.Message.Should().Contain("RechainLog").And.Contain("retry");
        }

        using (var db = KeyedLogWithPayloadsChangedOutsideTheStore())
        {
            var rewrite = () => db.Store.Maintenance.RewritePayloads([new(30, """{"rewritten":true}""")], Rows(LoggedEvents));
            rewrite.Should().Throw<StoreChainMismatchException>().Which.Message.Should().Contain("RechainLog").And.Contain("retry");
        }
    }

    [Fact]
    public void R20_a_newer_schema_refused_under_the_migrator_lock_after_the_chain_key_was_fetched_does_not_deny_the_fetch()
    {
        using var path = new TempDbPath();
        var supported = SqliteEventStore.MigrationScripts.Count;
        var newer = supported + 1;
        using (var connection = new SqliteConnectionFactory(Writable(path.DbFile)).Open())
            SqliteMigrator.Migrate(connection, SqliteEventStore.MigrationScripts.Take(supported - 1).ToList());

        // As R15: another writer raises the version between the migrator's unlocked read and its read under the lock,
        // after the store has fetched its chain key.
        var otherWriter = new SqliteConnectionFactory(Writable(path.DbFile));
        var checks = 0;
        var options = new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            SchemaVersionCheckedForTests = _ =>
            {
                if (++checks == 2)
                    SqliteRaw.Exec(otherWriter, $"PRAGMA user_version = {newer};");
            },
        };
        var vault = new LookupVault();

        var open = () => new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: vault.Provider());

        var refusal = open.Should().Throw<StoreSchemaVersionException>().Which;
        refusal.FoundVersion.Should().Be(newer);
        if (vault.Mints > 0)
            refusal.Message.Should().NotContain("No key was fetched", "the open fetched its chain key before the migrator refused");
    }

    [Fact]
    public async Task R20b_a_re_key_of_a_newer_source_after_a_payload_key_was_fetched_does_not_deny_the_fetch()
    {
        // The existing-target road: a retry first probes the completed target under the new payload key, so the new
        // provider is asked for its key before the source, raised to a newer schema in between, is refused.
        using var source = new TempDbPath();
        using var target = new TempDbPath();
        using (var writer = new SqliteEventStore(new SqliteConnectionFactory(Writable(source.DbFile)), new ManualClock(Origin),
            new MonotonicIdGenerator(), payloadKeyProvider: new InMemoryKeyProvider()))
        {
            for (var i = 1; i <= 3; i++)
                writer.Append(Data("s", i));
        }

        var newKeys = new LookupVault();
        Task<SqliteRekeyResult> Rekey() => SqliteEventStore.RekeyAsync(
            new SqliteRekeyRequest
            {
                Source = Writable(source.DbFile),
                CurrentPayloadKeyProvider = new InMemoryKeyProvider(),
                Target = Writable(target.DbFile),
                NewPayloadKeyProvider = newKeys.ProviderWithoutDestroy(),
            },
            new ManualClock(Origin), new MonotonicIdGenerator());

        (await Rekey()).Performed.Should().BeTrue("precondition: the first re-key completes its target");
        SqliteRaw.Exec(new SqliteConnectionFactory(Writable(source.DbFile)),
            $"PRAGMA user_version = {SqliteEventStore.MigrationScripts.Count + 1}; PRAGMA wal_checkpoint(TRUNCATE);");
        var fetchesBefore = newKeys.Fetches;

        var retry = Rekey;
        var abort = (await retry.Should().ThrowAsync<LedgerRekeyAbortedException>()).Which;

        abort.Reason.Should().Be(RekeyAbortReason.SourceUnopenable);
        abort.InnerException.Should().BeOfType<StoreSchemaVersionException>();
        abort.Message.Should().Contain("newer");
        newKeys.Fetches.Should().BeGreaterThan(fetchesBefore, "the probe of the existing target asks the new provider first");
        abort.Message.Should().NotContainEquivalentOf("no key was fetched", "the new provider was asked for its key")
            .And.NotContainEquivalentOf("before any key", "the new provider was asked for its key");
    }

    [Fact]
    public async Task R21_a_refused_re_key_of_a_pre_anchor_keyed_source_claims_the_source_untouched_only_if_it_is()
    {
        // Written by Metatron 0.21.2 at the schema before the head anchor, and never opened since.
        using var source = InspectorCli.CopyOfLegacyFixture("legacy-keyed-66.db");
        using var target = new TempDbPath();
        var legacyVersion = SqliteEventStore.HeadAnchorMigrationVersion - 1;
        SqliteRaw.ReadUserVersion(ReadOnlyFactory(source.DbFile)).Should().Be(legacyVersion, "precondition: the fixture predates the anchor");

        var rekey = () => SqliteEventStore.RekeyAsync(
            new SqliteRekeyRequest
            {
                Source = Writable(source.DbFile),
                CurrentChainKeyProvider = new InMemoryKeyProvider(),
                Target = Writable(target.DbFile),
                NewChainKeyProvider = new TestKeyVault("new").NonRevocable(),
            },
            new ManualClock(Origin), new MonotonicIdGenerator());

        var abort = (await rekey.Should().ThrowAsync<LedgerRekeyAbortedException>()).Which;
        abort.Reason.Should().Be(RekeyAbortReason.SourceIntegrityFailed);
        if (abort.Message.Contains("untouched", StringComparison.Ordinal))
        {
            var readOnly = ReadOnlyFactory(source.DbFile);
            SqliteRaw.ReadUserVersion(readOnly).Should().Be(legacyVersion, "the refusal says the source is untouched");
            SqliteRaw.TableExists(readOnly, "chain_head").Should().BeFalse("the refusal says the source is untouched");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void R22_the_inspector_does_not_call_a_chain_absent_when_only_the_first_row_lost_its_hash(bool dropAnchorTable)
    {
        using var path = new TempDbPath();
        var factory = InspectorCli.SeedStore(path.DbFile, 5, chainKeyProvider: new InMemoryKeyProvider());
        SqliteRaw.Exec(factory, "UPDATE events SET chain_hash = NULL WHERE sequence = 1;" + (dropAnchorTable ? " DROP TABLE chain_head;" : ""));
        using var chainKey = new UniqueEnvironmentVariable(ChainKeyHex());

        var (exit, stdout, stderr) = InspectorCli.Run("verify", path.DbFile, "--chain-key-env", chainKey.Name);

        exit.Should().Be(ExitCode.VerifyProblems, "stderr was: {0}", stderr);
        stderr.Should().Contain("Row 1 has no chain hash");
        stdout.Should().NotContain("not present on any row", "rows 2 to 5 still carry their chain hash");
        if (!dropAnchorTable)
            stdout.Should().Contain("head anchor:", "a chained log's anchor is reported");
    }

    [Fact]
    public async Task R23_a_retried_re_key_of_a_source_a_newer_release_migrated_names_the_newer_schema()
    {
        using var source = new TempDbPath();
        using var target = new TempDbPath();
        WriteLogAtSchemaVersion(source.DbFile, SqliteEventStore.MigrationScripts.Count);
        Task<SqliteRekeyResult> Rekey() => SqliteEventStore.RekeyAsync(
            new SqliteRekeyRequest { Source = Writable(source.DbFile), Target = Writable(target.DbFile) },
            new ManualClock(Origin), new MonotonicIdGenerator());
        (await Rekey()).Performed.Should().BeTrue("precondition: the first re-key completes its target");

        SqliteRaw.Exec(new SqliteConnectionFactory(Writable(source.DbFile)),
            $"PRAGMA user_version = {SqliteEventStore.MigrationScripts.Count + 1}; PRAGMA wal_checkpoint(TRUNCATE);");

        var retry = Rekey;
        var abort = (await retry.Should().ThrowAsync<LedgerRekeyAbortedException>()).Which;
        abort.Reason.Should().Be(RekeyAbortReason.SourceUnopenable);
        abort.Message.Should().Contain("newer").And.NotContain("contents differ");
        abort.InnerException.Should().BeOfType<StoreSchemaVersionException>();
    }

    [Fact]
    public void R24_a_batch_rewrite_that_stops_says_the_log_verifies_only_if_it_does()
    {
        // A keyed log with a pre-chain prefix, as an older build left it: rows 3 to 6 chained from genesis under the key
        // and anchored, and rows 1 and 2 with no chain hash below them.
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(Writable(path.DbFile));
        using var store = OpenStore(factory, keyed: true);
        for (var i = 1; i <= 6; i++)
            store.Append(Data("s", i));
        store.Maintenance.TruncateBelow(keepFromSequence: 3, coveredThroughSequence: 2);
        SqliteRaw.Exec(factory,
            """
            INSERT INTO events (sequence, id, occurred_at, stream_id, kind, payload, schema_version)
            VALUES (1, 'old-1', '2026-06-01T11:00:00.0000000+00:00', 's', 'test.n.v1', '{"n":-1}', 1),
                   (2, 'old-2', '2026-06-01T11:00:01.0000000+00:00', 's', 'test.n.v1', '{"n":-2}', 1);
            """);

        // Rows 4 and 5 commit one per window; the third rewrite names no event.
        var rewrite = () => store.Maintenance.RewritePayloads(
            [new(4, """{"n":44}"""), new(5, """{"n":55}"""), new(99, """{"n":99}""")], Rows(1));

        var refusal = rewrite.Should().Throw<InvalidOperationException>().Which;
        if (!store.VerifyIntegrity().IsValid)
            refusal.Message.Should().NotContain("the log verifies", "VerifyIntegrity reports the log invalid");
    }

    [Fact]
    public void R25_the_append_refusal_on_a_pre_anchor_keyed_log_does_not_send_its_owner_after_missing_events()
    {
        // Written by Metatron 0.21.2 before the head anchor existed; a keyed store opening it seeds no anchor.
        using var source = InspectorCli.CopyOfLegacyFixture("legacy-keyed-66.db");
        using var store = OpenStore(InspectorCli.PlaintextFactory(source.DbFile), keyed: true);

        var append = () => store.Append(Data("s", 67));

        var refusal = append.Should().Throw<StoreChainMismatchException>().Which;
        refusal.Message.Should().Contain("RechainLog").And.NotContain("the missing events",
            "the log predates the anchor: no event is known to be missing");
    }

    [Fact]
    public void R26_the_whole_log_check_of_a_keyed_log_fails_on_an_unsigned_row_at_sequence_0()
    {
        // Sequence 0 is a position the writer never assigns. A whole-log walk from 1 would take the row there as its
        // predecessor and never judge it, though ReadById returns it.
        using var db = new RollingRewriteDb(chainKey: new InMemoryKeyProvider());
        db.Store.Append(Enumerable.Range(1, 5).Select(i => Data("s", i)).ToList());
        // chain_hash and idempotency_key are left out, so both stay NULL.
        SqliteRaw.Exec(db.Factory,
            """
            INSERT INTO events (sequence, id, occurred_at, stream_id, kind, payload, schema_version, payload_codec,
                                correlation_id, causation_id, metadata)
            SELECT 0, 'outside-0', occurred_at, stream_id, kind, payload, schema_version, payload_codec,
                   correlation_id, causation_id, metadata
            FROM events WHERE sequence = 1;
            """);
        db.Store.ReadById("outside-0").Should().NotBeNull("precondition: the unsigned row is readable");

        db.Store.VerifyIntegrity().IsValid.Should().BeFalse("every row of a keyed log carries a chain hash");
        db.Store.VerifyIntegrity(fromSequence: 2).IsValid.Should().BeTrue("a ranged walk above 0 is seeded by row 1, as before");
    }

    [Fact]
    public void R27_a_writable_open_refuses_a_foreign_database_at_the_current_schema_version_and_changes_nothing()
    {
        // A misdirected DataSource: another program's database, with no events table, whose user_version happens to equal
        // the version this release reads. Rollback journal, so an open that writes nothing leaves the file's bytes alone.
        using var path = new TempDbPath();
        var options = Writable(path.DbFile, SqliteJournalMode.Delete);
        SqliteRaw.Exec(new SqliteConnectionFactory(options),
            "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT NOT NULL); INSERT INTO notes (body) VALUES ('kept'); "
            + $"PRAGMA user_version = {SqliteEventStore.MigrationScripts.Count};");
        var before = FileHash(path.DbFile);

        var open = () =>
        {
            using var store = OpenStore(new SqliteConnectionFactory(options), keyed: false);
        };

        open.Should().Throw<Exception>("the file holds no Metatron log");
        FileHash(path.DbFile).Should().Be(before, "a refused open changes nothing");
        SqliteRaw.TableExists(ReadOnlyFactory(path.DbFile), "events").Should().BeFalse("a refused open creates nothing");
    }

    [Fact]
    public void R27b_a_writable_open_refuses_a_foreign_database_one_schema_version_behind_and_changes_nothing()
    {
        // R27's misdirected DataSource, one schema version older: another program's database, with no events table,
        // whose user_version is the one before this release's. An open that took it for an older Metatron log would run
        // the last migration over it and leave its version moved on.
        using var path = new TempDbPath();
        var options = Writable(path.DbFile, SqliteJournalMode.Delete);
        var previousVersion = SqliteEventStore.MigrationScripts.Count - 1;
        SqliteRaw.Exec(new SqliteConnectionFactory(options),
            "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT NOT NULL); INSERT INTO notes (body) VALUES ('kept'); "
            + $"PRAGMA user_version = {previousVersion};");
        var before = FileHash(path.DbFile);

        var open = () =>
        {
            using var store = OpenStore(new SqliteConnectionFactory(options), keyed: false);
        };

        open.Should().Throw<StoreOpenException>("the file holds no Metatron log")
            .Which.Failure.Should().Be(StoreOpenFailure.NotADatabaseOrWrongKey);
        // The hash covers every page, so it also shows that no table was added.
        FileHash(path.DbFile).Should().Be(before, "a refused open changes nothing");
        SqliteRaw.ReadUserVersion(ReadOnlyFactory(path.DbFile)).Should().Be(previousVersion, "a refused open runs no migration");
    }

    [Fact]
    public void R28_a_bounded_rewrite_of_a_keyed_log_whose_row_lost_its_chain_hash_names_that_row()
    {
        using var db = new RollingRewriteDb(chainKey: new InMemoryKeyProvider());
        db.Store.Append(Enumerable.Range(1, 5).Select(i => Data("s", i)).ToList());
        SqliteRaw.Exec(db.Factory, "UPDATE events SET chain_hash = NULL WHERE sequence = 3;");

        var rewrite = () => db.Store.Maintenance.RewritePayloads([new(1, Shaped(1))]);

        var refusal = rewrite.Should().Throw<StoreChainMismatchException>("a keyed row with no hash is a damaged link").Which;
        ShouldBeLinkRefusal(refusal, db.DbFile, divergentSequence: 3, head: 5);
        refusal.Message.Should().NotContain("written before the hash chain", "the row is not legacy data");
    }
}
