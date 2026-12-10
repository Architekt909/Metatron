using CsCheck;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// ADR-0005 stream + bounded reads on <see cref="IEventLog"/>, the parts the store contract
/// (<see cref="Contracts.EventStoreContractTests"/>, which runs each read's semantics on both implementations)
/// does not cover: the swappability guarantee from ADR-0001, byte-for-byte parity between the SQLite store and the
/// in-memory double over the same appends, and the proof that the SQLite reads are index-served (ADR-0077).
/// </summary>
public sealed class EventLogReadsTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    // Round-robin across three streams so sequence != per-stream position: appending i = 0..8 yields
    // s0 -> seq {1,4,7}, s1 -> {2,5,8}, s2 -> {3,6,9}. That separation is what the stream-read asserts lean on.
    private static EventData Data(int i) => new()
    {
        StreamId = "s" + (i % 3),
        Kind = "test.kind.v1",
        Payload = $$"""{"i":{{i}}}""",
        SchemaVersion = 1,
    };

    private static void Seed(IEventWriter writer, int n)
    {
        for (var i = 0; i < n; i++)
            writer.Append(Data(i));
    }

    private static IEnumerable<long> Seqs(IEnumerable<EventEnvelope> events) => events.Select(e => e.Sequence);

    // ---- SQLite <-> in-memory parity --------------------------------------------------------------------

    [Fact]
    public void Sqlite_and_in_memory_return_identical_envelopes_for_every_read()
    {
        // Same deterministic clock + id generator feeding both stores ⇒ envelopes match field-for-field
        // (id, occurred_at, …), not just by sequence — so BeEquivalentTo is a strict parity check.
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        var memory = new InMemoryEventLog(new ManualClock(Origin), new MonotonicIdGenerator());
        for (var i = 0; i < 9; i++)
        {
            var data = Data(i);
            fixture.Store.Append(data);
            memory.Append(data);
        }

        void AssertSame(IReadOnlyList<EventEnvelope> a, IReadOnlyList<EventEnvelope> b) =>
            a.Should().BeEquivalentTo(b, o => o.WithStrictOrdering());

        AssertSame(fixture.Store.ReadStream("s2"), memory.ReadStream("s2"));
        AssertSame(fixture.Store.ReadStream("s0", afterSequence: 1), memory.ReadStream("s0", afterSequence: 1));
        AssertSame(fixture.Store.ReadLatest(4), memory.ReadLatest(4));
        AssertSame(fixture.Store.ReadLatest(100), memory.ReadLatest(100));
        AssertSame(fixture.Store.ReadStreamLatest("s1", 2), memory.ReadStreamLatest("s1", 2));   // ADR-0077
        AssertSame(fixture.Store.ReadStreamLatest("s1", 100), memory.ReadStreamLatest("s1", 100));
        AssertSame(fixture.Store.ReadFrom(2, 3), memory.ReadFrom(2, 3));

        // Single-event point lookup parity (ADR-0077): every position, plus one past the head (→ null both sides).
        for (long seq = 1; seq <= fixture.Store.LastSequence + 1; seq++)
            fixture.Store.ReadBySequence(seq).Should().BeEquivalentTo(memory.ReadBySequence(seq));
    }

    [Trait("Category", "Property")]
    [Fact]
    [Trait("Category", "Release")] // 54 s on the Mac, suite of 2026-11-09
    public void Property_sqlite_and_in_memory_agree_on_stream_and_bounded_reads()
    {
        // Random multi-stream logs; for random query parameters the two implementations must select and order
        // the exact same events. Compare by sequence (selection + order is the whole contract).
        var gen =
            from streams in Gen.Int[0, 4].List[0, 30]
            from after in Gen.Long[0, 32]
            from limit in Gen.Int[-2, 32]
            from count in Gen.Int[-2, 32]
            from streamPick in Gen.Int[0, 4]
            select (streams, after, limit, count, streamPick);

        gen.Sample(x =>
        {
            using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
            var memory = new InMemoryEventLog(new ManualClock(Origin), new MonotonicIdGenerator());
            foreach (var s in x.streams)
            {
                var data = new EventData { StreamId = "s" + s, Kind = "k", Payload = "{}", SchemaVersion = 1 };
                fixture.Store.Append(data);
                memory.Append(data);
            }

            var stream = "s" + x.streamPick;
            return Seqs(fixture.Store.ReadStream(stream, x.after)).SequenceEqual(Seqs(memory.ReadStream(stream, x.after)))
                && Seqs(fixture.Store.ReadLatest(x.count)).SequenceEqual(Seqs(memory.ReadLatest(x.count)))
                && Seqs(fixture.Store.ReadStreamLatest(stream, x.count)).SequenceEqual(Seqs(memory.ReadStreamLatest(stream, x.count)))
                && fixture.Store.ReadBySequence(x.after)?.Sequence == memory.ReadBySequence(x.after)?.Sequence
                && Seqs(fixture.Store.ReadFrom(x.after, x.limit)).SequenceEqual(Seqs(memory.ReadFrom(x.after, x.limit)));
        });
    }

    // ---- Index-served / no-scan proof (ADR-0077) --------------------------------------------------------

    private static SqliteConnectionFactory OpenSeparateFactory(string dbFile) =>
        // A second connection to the SAME temp file (WAL allows concurrent readers; Pooling=false on both) so we
        // can EXPLAIN the real statement out of band, mirroring CrossPlatformDeterminismTests.
        new(new SqliteDatabaseOptions { DataSource = dbFile, Pooling = false, AllowUnencryptedAtRest = true });

    [Fact]
    public void ReadStreamLatest_query_is_served_by_the_stream_index_with_no_temp_btree_sort()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        Seed(fixture.Store, 9);

        // The statement ReadStreamLatest runs, not a copy of it. If the (stream_id, sequence) index could not serve
        // the DESC order, SQLite would add a "USE TEMP B-TREE FOR ORDER BY" step: the O(N) hazard.
        var plan = SqliteRaw.ExplainQueryPlan(
            OpenSeparateFactory(fixture.DbFile),
            SqliteEventStore.ReadStreamLatestSql,
            ("$stream", "s0"), ("$count", 3));

        var detail = string.Join(" | ", plan);
        detail.Should().Contain("ix_events_stream");    // backward index-range scan on (stream_id, sequence)
        detail.Should().NotContain("TEMP B-TREE");       // already sorted by the index — no separate sort step
    }

    [Fact]
    public void ReadBySequence_query_is_a_primary_key_point_lookup_not_a_scan()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        Seed(fixture.Store, 9);

        // The statement ReadBySequence runs, not a copy of it.
        var plan = SqliteRaw.ExplainQueryPlan(
            OpenSeparateFactory(fixture.DbFile),
            SqliteEventStore.ReadBySequenceSql,
            ("$seq", 5L));

        // `sequence` is the table's INTEGER PRIMARY KEY (a rowid alias), so this is a direct rowid SEARCH — the
        // planner never emits a "SCAN" (full-table or index) for it.
        var detail = string.Join(" | ", plan);
        detail.Should().Contain("USING INTEGER PRIMARY KEY");
        detail.Should().NotContain("SCAN");
    }
}
