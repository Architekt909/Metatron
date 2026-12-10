using System.Globalization;
using Metatron.Maintenance;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using static Metatron.Tests.RollingRewrite;

namespace Metatron.Tests;

/// <summary>
/// A store opened with a chain configuration that did not write the log (job metatron-35355): the chain writes it
/// refuses with nothing written, the writes that go on, and the head anchor's failure sentence. Each fact opens real
/// stores on a temp file; an edit outside the store goes through a raw connection.
/// </summary>
public sealed class ChainConfigurationRefusalTests
{
    private static readonly DateTimeOffset Origin = new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);

    private const string NotVerifying = "does not verify under this store's chain configuration";
    private const string OtherConfiguration = "different chain key or mode";
    private const string NothingWritten = "No event was written or changed";

    private static EventData Data(int n) => new()
    {
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
    };

    // A chain key that a delegate returns for every name, with the fill byte as every byte of the key.
    private static DelegateKeyProvider ChainKey(byte fill)
    {
        static byte[] Key(byte value, int size) => Enumerable.Repeat(value, size).ToArray();
        return new DelegateKeyProvider((_, size) => Key(fill, size), destroy: null, lookup: (_, size) => Key(fill, size));
    }

    private static DelegateKeyProvider KeyA() => ChainKey(0xA1);

    private static DelegateKeyProvider KeyB() => ChainKey(0xB2);

    private static SqliteConnectionFactory Factory(TempDbPath path, bool readOnly = false) => new(new SqliteDatabaseOptions
    {
        DataSource = path.DbFile,
        Pooling = false,
        AllowUnencryptedAtRest = true,
        ReadOnly = readOnly,
    });

    private static SqliteEventStore Open(
        SqliteConnectionFactory factory, IKeyProvider? chainKey, string idPrefix, IKeyProvider? payloadKey = null) =>
        new(factory, new ManualClock(Origin), new MonotonicIdGenerator(idPrefix), chainKeyProvider: chainKey,
            payloadKeyProvider: payloadKey);

    // The key rows stored for one stream scope; a stream scope is stored as its stream id (TEXT).
    private static long StreamKeyRows(SqliteConnectionFactory factory, string streamId)
    {
        using var connection = factory.Open();
        using var count = connection.CreateCommand();
        // One count over the scope primary key of stream_keys: 0 when the stream has no key row.
        count.CommandText = "SELECT COUNT(*) FROM stream_keys WHERE scope = $scope;";
        count.Parameters.AddWithValue("$scope", streamId);
        return (long)count.ExecuteScalar()!;
    }

    // Writes `events` events under one configuration and closes the store.
    private static void WriteLog(SqliteConnectionFactory factory, IKeyProvider? chainKey, int events)
    {
        using var writer = Open(factory, chainKey, "w-");
        for (var n = 1; n <= events; n++)
            writer.Append(Data(n));
    }

    // What a refused write must leave as it found: the newest sequence, the event count and every stored row.
    private readonly record struct LogState(long NewestSequence, int EventCount, string Rows);

    private static LogState Capture(SqliteEventStore store, SqliteConnectionFactory factory) =>
        new(store.LastSequence, store.ReadFrom(0).Count, SqliteRaw.LogicalStateChecksum(factory));

    private static void ShouldBeRefusedWithNothingWritten(
        Exception? refusal, SqliteEventStore store, SqliteConnectionFactory factory, LogState before)
    {
        ShouldBeTheConfigurationRefusal(refusal, factory.DataSource, before.NewestSequence);
        store.LastSequence.Should().Be(before.NewestSequence, "a refused write appends nothing");
        store.ReadFrom(0).Should().HaveCount(before.EventCount, "a refused write appends nothing");
        SqliteRaw.LogicalStateChecksum(factory).Should().Be(before.Rows, "a refused write commits no row change");
    }

    private static void ShouldBeTheConfigurationRefusal(Exception? refusal, string storePath, long newestSequence)
    {
        refusal.Should().NotBeNull("neither of the two newest links recomputes under this store's chain configuration");
        refusal.Should().BeAssignableTo<InvalidOperationException>();

        var message = refusal!.Message;
        message.Should().Contain(storePath);
        message.Replace(storePath, string.Empty, StringComparison.Ordinal)
            .Should().Contain(newestSequence.ToString(CultureInfo.InvariantCulture), "the refusal names the newest sequence");
        message.Should().Contain(NotVerifying);
        message.Should().Contain(OtherConfiguration);
        message.Should().Contain(NothingWritten);
        message.Should().NotContainEquivalentOf("unkeyed");

        var verify = message.IndexOf(nameof(SqliteEventStore.VerifyIntegrity), StringComparison.Ordinal);
        var rechain = message.IndexOf("Maintenance." + nameof(ICompactionMaintenance.RechainLog), StringComparison.Ordinal);
        verify.Should().BeGreaterThanOrEqualTo(0, "the refusal names the verifier");
        rechain.Should().BeGreaterThan(verify, "the refusal names the verifier before the deliberate switch");
    }

    // ---- refused: neither of the two newest links recomputes ----------------------------------------------------------

    [Fact]
    public void An_unkeyed_log_reopened_with_a_chain_key_refuses_the_append_and_writes_nothing()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, chainKey: null, events: 3);

        using var store = Open(factory, new InMemoryKeyProvider(), "r-");
        var before = Capture(store, factory);

        var refusal = Record.Exception(() => store.Append(Data(4)));

        ShouldBeRefusedWithNothingWritten(refusal, store, factory, before);
    }

    [Fact]
    public void A_log_keyed_with_one_key_reopened_with_another_key_refuses_the_append_and_writes_nothing()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, KeyA(), events: 3);

        using var store = Open(factory, KeyB(), "r-");
        var before = Capture(store, factory);

        var refusal = Record.Exception(() => store.Append(Data(4)));

        ShouldBeRefusedWithNothingWritten(refusal, store, factory, before);
    }

    [Fact]
    public void A_batch_append_under_another_key_is_refused_whole()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, KeyA(), events: 3);

        using var store = Open(factory, KeyB(), "r-");
        var before = Capture(store, factory);

        var refusal = Record.Exception(() => store.Append([Data(4), Data(5)]));

        ShouldBeRefusedWithNothingWritten(refusal, store, factory, before);
    }

    [Fact]
    public async Task An_async_append_under_another_key_faults_with_the_refusal()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, KeyA(), events: 3);

        using var store = Open(factory, KeyB(), "r-");
        var before = Capture(store, factory);

        var refusal = await Record.ExceptionAsync(() => store.AppendAsync(Data(4)));

        ShouldBeRefusedWithNothingWritten(refusal, store, factory, before);
    }

    [Fact]
    public void An_append_with_the_right_expected_version_under_another_key_is_refused()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, KeyA(), events: 3);

        using var store = Open(factory, KeyB(), "r-");
        var before = Capture(store, factory);
        var expected = store.StreamVersion("s");

        var refusal = Record.Exception(() => store.Append(Data(4), expected));

        ShouldBeRefusedWithNothingWritten(refusal, store, factory, before);
    }

    [Fact]
    public void A_payload_rewrite_under_another_key_is_refused_and_the_row_keeps_its_payload()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, KeyA(), events: 3);

        using var store = Open(factory, KeyB(), "r-");
        var before = Capture(store, factory);

        var refusal = Record.Exception(() => store.Maintenance.RewritePayload(2, """{"redacted":true}"""));

        ShouldBeRefusedWithNothingWritten(refusal, store, factory, before);
    }

    [Fact]
    public void A_batched_payload_rewrite_under_another_key_is_refused_and_no_row_changes()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, KeyA(), events: 3);

        using var store = Open(factory, KeyB(), "r-");
        var before = Capture(store, factory);

        var refusal = Record.Exception(() => store.Maintenance.RewritePayloads([new PayloadRewrite(2, """{"redacted":true}""")]));

        ShouldBeRefusedWithNothingWritten(refusal, store, factory, before);
    }

    [Fact]
    public void A_truncation_that_removes_rows_under_another_key_is_refused_and_every_row_stays()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, KeyA(), events: 3);

        using var store = Open(factory, KeyB(), "r-");
        var before = Capture(store, factory);

        var refusal = Record.Exception(() => store.Maintenance.TruncateBelow(keepFromSequence: 2, coveredThroughSequence: 1));

        ShouldBeRefusedWithNothingWritten(refusal, store, factory, before);
    }

    [Fact]
    public void A_one_event_log_under_another_configuration_refuses_the_append()
    {
        // One row has one link, and it fails: there is no second link to weigh.
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, chainKey: null, events: 1);

        using var store = Open(factory, KeyA(), "r-");
        var before = Capture(store, factory);

        var refusal = Record.Exception(() => store.Append(Data(2)));

        ShouldBeRefusedWithNothingWritten(refusal, store, factory, before);
    }

    [Fact]
    public void A_store_whose_log_another_instance_rechained_under_another_key_refuses_its_next_append()
    {
        // Store A writes the log and stays open; store B re-chains the log under key B before A appends again.
        using var path = new TempDbPath();
        var factory = Factory(path);
        using var storeA = Open(factory, KeyA(), "a-");
        for (var n = 1; n <= 3; n++)
            storeA.Append(Data(n));

        using var storeB = Open(factory, KeyB(), "b-");
        storeB.Maintenance.RechainLog();
        var before = Capture(storeA, factory);

        var refusal = Record.Exception(() => storeA.Append(Data(4)));

        ShouldBeRefusedWithNothingWritten(refusal, storeA, factory, before);
        storeB.VerifyIntegrity().IsValid.Should().BeTrue("the log stays whole under key B");
    }

    [Fact]
    public void A_batched_payload_rewrite_refused_after_a_committed_window_names_what_committed()
    {
        // Store A rewrites under key A one window at a time; after the first window commits, store B re-chains the log
        // under key B, so the next window is refused while the first one stays committed.
        using var path = new TempDbPath();
        var factory = Factory(path);
        using var storeA = Open(factory, KeyA(), "a-");
        for (var n = 1; n <= 6; n++)
            storeA.Append(Data(n));

        PayloadRewriteProgress? committed = null;
        var progress = new SyncProgress(report =>
        {
            if (committed is not null)
                return;
            committed = report;
            using var storeB = Open(factory, KeyB(), "b-");
            storeB.Maintenance.RechainLog();
        });

        var refusal = Record.Exception(() => storeA.Maintenance.RewritePayloads(
            [new PayloadRewrite(1, """{"redacted":1}"""), new PayloadRewrite(4, """{"redacted":4}""")], Rows(2), progress));

        committed.Should().NotBeNull("precondition: the first window committed before the refusal");
        refusal.Should().BeAssignableTo<InvalidOperationException>();
        var message = refusal!.Message;
        message.Should().Contain(NotVerifying);
        message.Should().Contain(NothingWritten + " by this transaction", "the refused transaction wrote nothing");
        message.Should().NotContain(NothingWritten + ".", "an earlier window of this call committed");
        message.Should().NotContain("the log verifies", "the refusal found that the log does not verify under this store");
        message.Should().Contain(
            $"last rewritten sequence {committed!.LastRewrittenSequence.ToString(CultureInfo.InvariantCulture)}",
            "the refusal names the resume point");
    }

    [Fact]
    public void A_refused_first_append_to_a_new_encrypted_stream_stores_no_key_and_the_right_store_then_appends_to_it()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        var payloadA = ChainKey(0xC3);
        using (var writer = Open(factory, KeyA(), "w-", payloadA))
        {
            for (var n = 1; n <= 3; n++)
                writer.Append(Data(n));
        }

        var fresh = Data(4) with { StreamId = "fresh" };
        // The foreign payload key cannot decrypt stream s, so the state is captured without reading payloads.
        using (var foreign = Open(factory, KeyB(), "b-", ChainKey(0xD4)))
        {
            var rows = SqliteRaw.LogicalStateChecksum(factory);

            var refusal = Record.Exception(() => foreign.Append(fresh));

            StreamKeyRows(factory, "fresh").Should().Be(0, "a refused append stores no key for the new stream");
            ShouldBeTheConfigurationRefusal(refusal, factory.DataSource, newestSequence: 3);
            foreign.LastSequence.Should().Be(3, "a refused write appends nothing");
            SqliteRaw.LogicalStateChecksum(factory).Should().Be(rows, "a refused write commits no row change");
        }

        using var right = Open(factory, KeyA(), "a-", payloadA);
        right.Append(fresh).Sequence.Should().Be(4);
        right.ReadStream("fresh").Should().ContainSingle().Which.Payload.Should().Be(fresh.Payload);
    }

    [Fact]
    public void A_pre_chain_head_over_a_chained_row_refuses_another_key_and_the_right_key_appends()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, KeyA(), events: 3);
        SqliteRaw.Exec(factory, "UPDATE events SET chain_hash = NULL WHERE sequence = 3;");

        using (var foreign = Open(factory, KeyB(), "b-"))
        {
            var before = Capture(foreign, factory);

            var refusal = Record.Exception(() => foreign.Append(Data(4)));

            ShouldBeRefusedWithNothingWritten(refusal, foreign, factory, before);
        }

        using var right = Open(factory, KeyA(), "a-");

        // Key A passes the configuration test, so what refuses it is the head anchor, which names the head row's old
        // hash (metatron-46943): the configuration sentence is absent.
        var anchorRefusal = Record.Exception(() => right.Append(Data(4)));
        anchorRefusal.Should().BeOfType<StoreChainMismatchException>();
        anchorRefusal!.Message.Should().Contain("does not match the head row at sequence 3").And.NotContain(NotVerifying);

        // Once the anchor names the head as it now stands (sequence 3, a pre-chain head anchoring as genesis, under key
        // A's 32 bytes of 0xA1), the configuration test alone decides.
        var keyA = Enumerable.Repeat((byte)0xA1, ChainHash.Length).ToArray();
        SqliteRaw.WriteHeadAnchor(factory, 3, ChainHash.ComputeHeadAnchor(keyA, 3, ChainHash.Genesis));
        right.Append(Data(4)).Sequence.Should().Be(4, "the chained row below the head recomputes under key A");
    }

    [Fact]
    public void A_payload_rewrite_of_a_sole_head_at_the_largest_sequence_under_another_key_is_refused()
    {
        // The public surface never assigns long.MaxValue on its own: one raw edit of the AUTOINCREMENT counter puts the
        // next append there, and a truncation under key A leaves that row as the whole log.
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, KeyA(), events: 1);
        SqliteRaw.Exec(factory, $"UPDATE sqlite_sequence SET seq = {long.MaxValue - 1} WHERE name = 'events';");
        using (var writer = Open(factory, KeyA(), "w2-"))
        {
            writer.Append(Data(2)).Sequence.Should().Be(long.MaxValue, "precondition: the head sits at the largest sequence");
            writer.Maintenance.TruncateBelow(keepFromSequence: long.MaxValue, coveredThroughSequence: long.MaxValue - 1)
                .Should().Be(1, "precondition: the head is the only row");
        }

        using var store = Open(factory, KeyB(), "r-");
        var before = Capture(store, factory);

        var refusal = Record.Exception(() => store.Maintenance.RewritePayload(long.MaxValue, """{"redacted":true}"""));

        ShouldBeRefusedWithNothingWritten(refusal, store, factory, before);
    }

    [Fact]
    public void A_batched_payload_rewrite_whose_first_target_is_past_the_head_names_the_missing_event_under_another_key()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, KeyA(), events: 3);

        using var store = Open(factory, KeyB(), "r-");
        var before = SqliteRaw.LogicalStateChecksum(factory);

        var refusal = Record.Exception(() => store.Maintenance.RewritePayloads([new PayloadRewrite(4, """{"redacted":4}""")]));

        refusal.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Contain("no event at sequence 4", "the missing event is the error a caller can act on");
        SqliteRaw.LogicalStateChecksum(factory).Should().Be(before);
    }

    // ---- refused writers stay ahead of the configuration test, or never meet it ----------------------------------------

    [Fact]
    public void A_read_only_store_under_another_key_refuses_as_read_only()
    {
        using var path = new TempDbPath();
        WriteLog(Factory(path), KeyA(), events: 3);

        using var store = Open(Factory(path, readOnly: true), KeyB(), "r-");

        var refusal = Record.Exception(() => store.Append(Data(4)));

        refusal.Should().BeOfType<StoreReadOnlyException>();
        refusal!.Message.Should().NotContain(NotVerifying);
        store.LastSequence.Should().Be(3);
    }

    [Fact]
    public void A_payload_rewrite_of_the_head_over_a_damaged_row_below_it_names_the_damaged_row()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, KeyA(), events: 3);
        SqliteRaw.Exec(factory, "UPDATE events SET chain_hash = x'0102' WHERE sequence = 2;");

        using var store = Open(factory, KeyA(), "r-");
        var before = SqliteRaw.LogicalStateChecksum(factory);

        var refusal = Record.Exception(() => store.Maintenance.RewritePayload(3, """{"redacted":true}"""));

        refusal.Should().BeAssignableTo<InvalidOperationException>();
        refusal!.Message.Should().Contain("stored at sequence 2");
        refusal.Message.Should().Contain("will not extend a damaged chain");
        refusal.Message.Should().NotContain(NotVerifying);
        SqliteRaw.LogicalStateChecksum(factory).Should().Be(before);
    }

    [Fact]
    public void An_empty_batch_under_another_key_returns_nothing_and_is_not_refused()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, KeyA(), events: 3);

        using var store = Open(factory, KeyB(), "r-");
        var before = SqliteRaw.LogicalStateChecksum(factory);

        store.Append(Array.Empty<EventData>()).Should().BeEmpty();

        SqliteRaw.LogicalStateChecksum(factory).Should().Be(before);
    }

    [Fact]
    public void A_truncation_that_removes_nothing_under_another_key_returns_zero_and_is_not_refused()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, KeyA(), events: 3);

        using var store = Open(factory, KeyB(), "r-");
        var before = SqliteRaw.LogicalStateChecksum(factory);

        store.Maintenance.TruncateBelow(keepFromSequence: 1, coveredThroughSequence: 0).Should().Be(0);

        SqliteRaw.LogicalStateChecksum(factory).Should().Be(before);
    }

    [Fact]
    public void RechainLog_under_a_new_key_is_not_refused_and_the_same_store_then_appends()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, chainKey: null, events: 3);

        using var store = Open(factory, KeyA(), "r-");
        store.Maintenance.RechainLog();
        store.Append(Data(4)).Sequence.Should().Be(4);

        store.VerifyIntegrity().IsValid.Should().BeTrue();
        store.VerifyHead().IsIntact.Should().BeTrue();
    }

    // ---- goes on: a link recomputes under the store's configuration, or there is no link to test --------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_log_reopened_with_the_configuration_that_wrote_it_appends(bool keyed)
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, keyed ? KeyA() : null, events: 3);

        // A fresh provider with the same key bytes: the test is about the key, not the provider instance.
        using var store = Open(factory, keyed ? KeyA() : null, "r-");
        store.Append(Data(4)).Sequence.Should().Be(4);

        store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    public void A_newest_row_edited_alone_does_not_refuse_the_append_and_stays_a_reported_divergence()
    {
        // The edit breaks the newest link only; the link below it still recomputes under key A.
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, KeyA(), events: 3);
        SqliteRaw.Exec(factory, """UPDATE events SET payload = '{"n":99}' WHERE sequence = 3;""");

        using var store = Open(factory, KeyA(), "r-");
        store.Append(Data(4)).Sequence.Should().Be(4);

        var report = store.VerifyIntegrity();
        report.IsValid.Should().BeFalse("the edited row's own link still fails");
        report.FirstDivergenceSequence.Should().Be(3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_log_whose_rows_all_predate_the_chain_appends_unkeyed_and_appends_keyed_only_after_RechainLog(bool keyed)
    {
        // A real legacy log: its rows predate the chain and its schema predates the head anchor (migration #8). An
        // unkeyed store seeds the anchor over the pre-chain head at open and counts the rows as pre-chain. A keyed store
        // seeds none, since on a keyed log a row with no chain hash was written outside the store, so it refuses the
        // append with nothing written until RechainLog signs the log as it stands.
        using var path = new TempDbPath();
        var factory = Factory(path);
        using (var connection = factory.Open())
            SqliteMigrator.Migrate(connection, SqliteEventStore.MigrationScripts.Take(SqliteEventStore.HeadAnchorMigrationVersion - 1).ToList());
        SqliteRaw.InsertPreChainRows(factory, 2);

        using var store = Open(factory, keyed ? KeyA() : null, "r-");
        if (keyed)
        {
            var before = Capture(store, factory);
            var append = () => store.Append(Data(1));
            append.Should().Throw<StoreChainMismatchException>().WithMessage("*RechainLog*");
            Capture(store, factory).Should().Be(before, "a refused append writes nothing");
            store.Maintenance.RechainLog();
        }

        store.Append(Data(1)).Sequence.Should().Be(3);

        var report = store.VerifyIntegrity();
        report.IsValid.Should().BeTrue();
        report.PreChainCount.Should().Be(keyed ? 0 : 2, keyed ? "RechainLog signed every row" : "the legacy rows count as pre-chain");
    }

    [Fact]
    public void An_empty_log_appends_under_any_configuration()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, chainKey: null, events: 0);

        using var store = Open(factory, KeyA(), "r-");
        store.Append(Data(1)).Sequence.Should().Be(1);

        store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    public void A_truncation_that_keeps_only_the_head_goes_on_and_the_next_append_goes_on()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, KeyA(), events: 3);

        using (var truncating = Open(factory, KeyA(), "t-"))
        {
            truncating.Maintenance.TruncateBelow(keepFromSequence: 3, coveredThroughSequence: 2).Should().Be(2);
            truncating.VerifyIntegrity().IsValid.Should().BeTrue();
        }

        using var store = Open(factory, KeyA(), "r-");
        store.Append(Data(4)).Sequence.Should().Be(4);

        store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    public void A_same_key_writer_moving_the_head_does_not_refuse_the_first_store()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        using var storeA = Open(factory, KeyA(), "a-");
        for (var n = 1; n <= 3; n++)
            storeA.Append(Data(n));

        using (var second = Open(factory, KeyA(), "b-"))
            second.Append(Data(4));

        storeA.Append(Data(5)).Sequence.Should().Be(5);

        storeA.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    // ---- a pending bounded re-chain (ADR-0086): its break at, below and beyond the head --------------------------------

    [Fact]
    public void An_append_goes_on_when_the_break_of_a_pending_rechain_is_the_head()
    {
        // The precondition checks that the stopped walk left its break at the head.
        using var db = new RollingRewriteDb(chainKey: new InMemoryKeyProvider());
        Seed(db.Store, 6);
        StopAfter(db.Store, [new PayloadRewrite(2, Shaped(2))], Rows(4), windows: 1);
        BreakSequence(db.Factory).Should().Be(db.Store.LastSequence, "precondition: the break is the head");

        using var store = db.Open();
        store.Append(Data(7)).Sequence.Should().Be(7);

        store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    public void An_append_goes_on_when_the_break_of_a_pending_rechain_is_below_the_head()
    {
        using var db = new RollingRewriteDb(chainKey: new InMemoryKeyProvider());
        Seed(db.Store, 10);
        StopAfter(db.Store, [new PayloadRewrite(2, Shaped(2))], Rows(4), windows: 1);
        BreakSequence(db.Factory).Should().BeLessThan(db.Store.LastSequence, "precondition: the break is below the head");

        using var store = db.Open();
        store.Append(Data(11)).Sequence.Should().Be(11);

        store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    public void An_append_goes_on_when_a_rechain_marker_names_a_sequence_beyond_the_head()
    {
        using var db = new RollingRewriteDb();
        Seed(db.Store, 3);
        var head = db.Store.LastSequence;
        var beyond = head + 2;
        var oldPredecessor = db.Store.ChainHashAt(1)!;
        var newPredecessor = db.Store.ChainHashAt(head)!;
        var marker = ChainHash.ComputeRechainMarker(null, beyond, oldPredecessor, newPredecessor);
        SqliteRaw.Exec(db.Factory,
            "INSERT INTO chain_rechain (id, break_sequence, old_predecessor_hash, new_predecessor_hash, marker) VALUES (1, "
            + beyond.ToString(CultureInfo.InvariantCulture)
            + ", x'" + Convert.ToHexString(oldPredecessor)
            + "', x'" + Convert.ToHexString(newPredecessor)
            + "', x'" + Convert.ToHexString(marker) + "');");

        using var store = db.Open();
        store.Append(Data(4)).Sequence.Should().Be(head + 1);

        var report = store.VerifyIntegrity();
        report.IsValid.Should().BeFalse("the walk reports a marker whose break names no row");
        report.FirstDivergenceSequence.Should().Be(beyond);
    }

    // ---- the head anchor's failure sentence: recorded against found ----------------------------------------------------

    [Fact]
    public void A_head_below_the_recorded_head_reads_as_dropped_events()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, KeyA(), events: 5);
        SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence > 3;");
        var recorded = SqliteRaw.ReadHeadAnchor(factory).Sequence;

        using var store = Open(factory, KeyA(), "r-");
        var head = store.VerifyHead();

        head.Status.Should().Be(HeadIntegrityStatus.TailTruncated);
        head.HeadSequence.Should().BeLessThan(recorded, "precondition: found is below recorded");
        foreach (var failure in new[] { head.Failure, store.VerifyIntegrity().Failure })
        {
            failure.Should().Contain(recorded.ToString(CultureInfo.InvariantCulture));
            failure.Should().Contain(head.HeadSequence.ToString(CultureInfo.InvariantCulture));
            failure.Should().Contain("the newest events were dropped");
        }
    }

    [Fact]
    public void VerifyHead_under_another_key_with_equal_sequences_names_a_rewrite_or_another_key_and_no_drop()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        WriteLog(factory, KeyA(), events: 3);
        var recorded = SqliteRaw.ReadHeadAnchor(factory).Sequence;

        using var store = Open(factory, KeyB(), "r-");
        var head = store.VerifyHead();

        head.Status.Should().Be(HeadIntegrityStatus.AnchorMismatch);
        head.HeadSequence.Should().Be(recorded, "precondition: found equals recorded");
        head.Failure.Should().Contain(head.HeadSequence.ToString(CultureInfo.InvariantCulture));
        head.Failure.Should().Contain("rewritten");
        head.Failure.Should().Contain(OtherConfiguration);
        head.Failure.Should().NotContain("dropped");
    }

    [Fact]
    public void A_head_above_the_recorded_head_reads_as_a_rolled_back_anchor_and_no_drop()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        using var store = Open(factory, KeyA(), "w-");
        for (var n = 1; n <= 3; n++)
            store.Append(Data(n));
        var earlier = SqliteRaw.ReadHeadAnchor(factory);
        store.Append(Data(4));
        store.Append(Data(5));
        SqliteRaw.WriteHeadAnchor(factory, earlier.Sequence, earlier.Anchor);

        var head = store.VerifyHead();

        head.Status.Should().Be(HeadIntegrityStatus.AnchorMismatch);
        head.HeadSequence.Should().BeGreaterThan(earlier.Sequence, "precondition: found is above recorded");
        foreach (var failure in new[] { head.Failure, store.VerifyIntegrity().Failure })
        {
            failure.Should().Contain(earlier.Sequence.ToString(CultureInfo.InvariantCulture));
            failure.Should().Contain(head.HeadSequence.ToString(CultureInfo.InvariantCulture));
            failure.Should().Contain("rolled back");
            failure.Should().NotContain("dropped");
        }
    }
}
