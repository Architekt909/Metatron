using Metatron.Snapshots;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// A truncation that erases every event of a stream keeps the stream's version: <see cref="IEventLog.StreamVersion"/>
/// still reads the sequence of the stream's last event, and an expected-version append is judged against it. Each fact
/// drives a file-backed store through its public surface; every sequence, version and count comes from the test's own
/// appends or from the member that holds it.
/// </summary>
public sealed class RetentionStreamVersionTests
{
    private static readonly DateTimeOffset Origin = new(2026, 12, 9, 9, 0, 0, TimeSpan.Zero);

    private static EventData Data(string stream, int n) => new()
    {
        StreamId = stream,
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
    };

    private static SqliteConnectionFactory Factory(TempDbPath path, bool readOnly = false) => new(new SqliteDatabaseOptions
    {
        DataSource = path.DbFile,
        Pooling = false,
        AllowUnencryptedAtRest = true,
        ReadOnly = readOnly,
    });

    // Each store takes its own id prefix, so two stores on one file never mint the same event id.
    private static SqliteEventStore Open(SqliteConnectionFactory factory, string idPrefix, IKeyProvider? chainKey = null) =>
        new(factory, new ManualClock(Origin), new MonotonicIdGenerator(idPrefix), chainKeyProvider: chainKey);

    // A chain key that a delegate returns for every name, with the fill byte as every byte of the key.
    private static DelegateKeyProvider ChainKey(byte fill)
    {
        static byte[] Key(byte value, int size) => Enumerable.Repeat(value, size).ToArray();
        return new DelegateKeyProvider((_, size) => Key(fill, size), destroy: null, lookup: (_, size) => Key(fill, size));
    }

    // The envelopes of the common arrange, in append order. H is the sequence of its one "s" event.
    private sealed record TheLog(IReadOnlyList<EventEnvelope> Appended)
    {
        public long H => Appended.Single(e => e.StreamId == "s").Sequence;

        public int CountBelow(long keepFromSequence) => Appended.Count(e => e.Sequence < keepFromSequence);
    }

    // The common arrange: "o" once, "s" once with expected version 0, then "o" once more.
    private static TheLog WriteTheLog(SqliteEventStore store) => new(
    [
        store.Append(Data("o", 1)),
        store.Append(Data("s", 1), expectedStreamVersion: 0),
        store.Append(Data("o", 2)),
    ]);

    // The common arrange, then a truncation that keeps from h + 1: the one "s" event goes, the second "o" event stays.
    private static (TheLog Log, long Removed) WriteTheLogAndEraseStreamS(SqliteEventStore store)
    {
        var log = WriteTheLog(store);
        var removed = store.Maintenance.TruncateBelow(keepFromSequence: log.H + 1, coveredThroughSequence: log.H);
        return (log, removed);
    }

    // Fact 9's arrange: "a" twice, "b" once, then "c" once, so the "c" event is the newest.
    private static IReadOnlyList<EventEnvelope> WriteTwoStreamsThenC(SqliteEventStore store) =>
    [
        store.Append(Data("a", 1)),
        store.Append(Data("a", 2)),
        store.Append(Data("b", 1)),
        store.Append(Data("c", 1)),
    ];

    // The append at `expected` is refused with the stream, the expectation and `actual`, and appends nothing.
    private static void ShouldRefuse(SqliteEventStore store, string streamId, long expected, long actual)
    {
        var newestBefore = store.LastSequence;

        var conflict = store.Invoking(s => s.Append(Data(streamId, 0), expectedStreamVersion: expected))
            .Should().Throw<ConcurrencyException>().Which;

        conflict.StreamId.Should().Be(streamId);
        conflict.ExpectedStreamVersion.Should().Be(expected);
        conflict.ActualStreamVersion.Should().Be(actual);
        store.LastSequence.Should().Be(newestBefore, "a refused append writes no event");
    }

    [Fact]
    public void R01_a_truncation_that_erases_every_event_of_a_stream_keeps_the_streams_version()
    {
        using var path = new TempDbPath();
        using var store = Open(Factory(path), "w-");

        var (log, removed) = WriteTheLogAndEraseStreamS(store);

        removed.Should().Be(log.CountBelow(log.H + 1));
        store.StreamVersion("s").Should().Be(log.H, "the stream's last event was at h before the truncation erased it");
    }

    [Fact]
    public void R02_an_erased_stream_refuses_every_expectation_but_its_version_and_appends_at_its_version()
    {
        using var path = new TempDbPath();
        using var store = Open(Factory(path), "w-");
        var h = WriteTheLogAndEraseStreamS(store).Log.H;

        long[] staleExpectations = [0, h - 1, h + 1];
        foreach (var stale in staleExpectations)
            ShouldRefuse(store, "s", expected: stale, actual: h);

        var appended = store.Append(Data("s", 2), expectedStreamVersion: h);
        store.StreamVersion("s").Should().Be(appended.Sequence);
    }

    [Fact]
    public void R03_a_truncation_that_keeps_the_streams_last_event_leaves_the_streams_version_at_it()
    {
        using var path = new TempDbPath();
        using var store = Open(Factory(path), "w-");
        var h = WriteTheLog(store).H;

        store.Maintenance.TruncateBelow(keepFromSequence: h, coveredThroughSequence: h - 1);

        store.StreamVersion("s").Should().Be(h);
        ShouldRefuse(store, "s", expected: 0, actual: h);
    }

    [Fact]
    public void R04_a_stream_erased_twice_keeps_the_sequence_of_its_newer_last_event()
    {
        using var path = new TempDbPath();
        using var store = Open(Factory(path), "w-");
        var h = WriteTheLogAndEraseStreamS(store).Log.H;
        // The caller's next append to the stream expects the version the store reports for it.
        var h2 = store.Append(Data("s", 2), expectedStreamVersion: store.StreamVersion("s")).Sequence;
        store.Append(Data("o", 3));

        store.Maintenance.TruncateBelow(keepFromSequence: h2 + 1, coveredThroughSequence: h2);

        store.StreamVersion("s").Should().Be(h2);
        ShouldRefuse(store, "s", expected: h, actual: h2);
    }

    [Fact]
    public void R05_a_snapshot_covered_truncation_that_erases_a_stream_keeps_the_streams_version()
    {
        using var path = new TempDbPath();
        using var store = Open(Factory(path), "w-");
        var log = WriteTheLog(store);
        new SqliteSnapshotStore(store).Save(new Snapshot { ProjectionName = "p", ThroughSequence = log.H, State = [0], CreatedAt = Origin });

        var removed = store.Maintenance.TruncateBelow(log.H + 1, coveredProjections: ["p"]);

        removed.Should().Be(log.CountBelow(log.H + 1));
        store.StreamVersion("s").Should().Be(log.H);
        ShouldRefuse(store, "s", expected: 0, actual: log.H);
        var appended = store.Append(Data("s", 2), expectedStreamVersion: log.H);
        store.StreamVersion("s").Should().Be(appended.Sequence);
    }

    [Fact]
    public void R06_a_reopened_store_a_second_live_store_and_a_read_only_store_each_keep_an_erased_streams_version()
    {
        using var path = new TempDbPath();
        long h;
        using (var first = Open(Factory(path), "w-"))
            h = WriteTheLogAndEraseStreamS(first).Log.H;

        using var reopened = Open(Factory(path), "a-");
        using var second = Open(Factory(path), "b-");
        using var readOnly = Open(Factory(path, readOnly: true), "r-");

        foreach (var (name, store) in new[] { ("reopened", reopened), ("second", second), ("read-only", readOnly) })
            store.StreamVersion("s").Should().Be(h, "the {0} store reads the version the file holds", name);
        foreach (var store in new[] { reopened, second })
            ShouldRefuse(store, "s", expected: 0, actual: h);
    }

    [Fact]
    public async Task R07_an_async_append_expecting_version_zero_on_an_erased_stream_is_refused()
    {
        using var path = new TempDbPath();
        using var store = Open(Factory(path), "w-");
        var h = WriteTheLogAndEraseStreamS(store).Log.H;
        var newestBefore = store.LastSequence;

        var conflict = (await store.Awaiting(s => s.AppendAsync(Data("s", 2), expectedStreamVersion: 0))
            .Should().ThrowAsync<ConcurrencyException>()).Which;

        conflict.ActualStreamVersion.Should().Be(h);
        store.LastSequence.Should().Be(newestBefore, "a refused append writes no event");
    }

    [Fact]
    public void R08_a_truncation_above_the_head_keeps_each_streams_version_and_a_never_written_stream_reads_zero()
    {
        using var path = new TempDbPath();
        using var store = Open(Factory(path), "w-");
        var appended = new List<EventEnvelope>();
        string[] interleaved = ["a", "b", "a", "c", "b", "c", "a"];
        foreach (var stream in interleaved)
            appended.Add(store.Append(Data(stream, appended.Count)));
        var lastOfEachStream = appended.GroupBy(e => e.StreamId).ToDictionary(g => g.Key, g => g.Max(e => e.Sequence));
        var head = store.LastSequence;

        store.Maintenance.TruncateBelow(keepFromSequence: head + 1, coveredThroughSequence: head);

        store.StreamVersion("z").Should().Be(0, "no event of \"z\" was ever written");
        store.Append(Data("z", 1), expectedStreamVersion: 0).StreamId.Should().Be("z");
        lastOfEachStream.Keys.ToDictionary(stream => stream, store.StreamVersion).Should().Equal(lastOfEachStream);
    }

    [Fact]
    public void R09a_a_truncation_that_erases_two_streams_returns_the_count_of_events_it_removed()
    {
        using var path = new TempDbPath();
        using var store = Open(Factory(path), "w-");
        var appended = WriteTwoStreamsThenC(store);
        var c = appended[^1].Sequence;

        var removed = store.Maintenance.TruncateBelow(keepFromSequence: c, coveredThroughSequence: c - 1);

        removed.Should().Be(appended.Count(e => e.Sequence < c));
    }

    [Fact]
    public void R09b_a_second_truncation_with_nothing_below_keep_returns_zero_and_changes_no_row()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        using var store = Open(factory, "w-");
        var c = WriteTwoStreamsThenC(store)[^1].Sequence;
        store.Maintenance.TruncateBelow(keepFromSequence: c, coveredThroughSequence: c - 1);
        var rowsBefore = SqliteRaw.LogicalStateChecksum(factory);

        var removed = store.Maintenance.TruncateBelow(keepFromSequence: c, coveredThroughSequence: c - 1);

        removed.Should().Be(0);
        SqliteRaw.LogicalStateChecksum(factory).Should().Be(rowsBefore, "a truncation with nothing below keep writes nothing");
    }

    [Fact]
    public void R09c_a_truncation_refused_under_another_chain_key_changes_no_row()
    {
        using var path = new TempDbPath();
        var factory = Factory(path);
        TheLog log;
        using (var writer = Open(factory, "w-", ChainKey(0xA1)))
            log = WriteTheLog(writer);

        using var store = Open(factory, "r-", ChainKey(0xB2));
        // Keep from h + 1: the truncation, were it not refused, would erase every event of "s".
        var keep = log.H + 1;
        var events = store.ReadFrom(0);
        var newestBefore = store.LastSequence;
        var rowsBefore = SqliteRaw.LogicalStateChecksum(factory);

        var refusal = Record.Exception(() => store.Maintenance.TruncateBelow(keepFromSequence: keep, coveredThroughSequence: keep - 1));

        refusal.Should().BeAssignableTo<InvalidOperationException>("the log's links do not verify under this store's chain key");
        store.LastSequence.Should().Be(newestBefore, "a refused truncation removes no event");
        store.ReadFrom(0).Should().HaveCount(events.Count, "a refused truncation removes no event");
        SqliteRaw.LogicalStateChecksum(factory).Should().Be(rowsBefore, "a refused truncation commits no row change");
    }

    [Fact]
    public void R10_a_log_from_the_previous_schema_opens_with_its_rows_and_keeps_an_erased_streams_version()
    {
        const int preChainRows = 2;
        using var path = new TempDbPath();
        var factory = Factory(path);
        var supported = SqliteEventStore.MigrationScripts.Count;
        using (var connection = factory.Open())
            SqliteMigrator.Migrate(connection, SqliteEventStore.MigrationScripts.Take(supported - 1).ToList());
        SqliteRaw.InsertPreChainRows(factory, preChainRows);

        using var store = Open(factory, "w-");

        SqliteRaw.ReadUserVersion(factory).Should().Be(supported, "a writable open migrates the file to this release's schema");
        var rows = store.ReadFrom(0);
        rows.Should().HaveCount(preChainRows).And.OnlyContain(e => e.StreamId == "s", "the open keeps the rows the file held");

        store.Maintenance.RechainLog();
        var h = rows[^1].Sequence;
        store.Append(Data("o", 1));
        store.Maintenance.TruncateBelow(keepFromSequence: h + 1, coveredThroughSequence: h);

        store.StreamVersion("s").Should().Be(h);
        ShouldRefuse(store, "s", expected: 0, actual: h);
    }
}
