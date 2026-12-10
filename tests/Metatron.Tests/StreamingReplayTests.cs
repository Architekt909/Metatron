using Metatron.Projections;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Full replay and the cold-archive export page INTERNALLY through the bounded
/// <see cref="IEventLog.ReadFrom(long, int)"/> primitive (ADR-0005) rather than materializing the whole
/// log/range in RAM — so memory stays bounded regardless of log size. These pin the behavior (identical
/// results, order, exceptions) AND the mechanism (paged, never a single unbounded read) so a future
/// "simplify" back to a whole-log read fails here, not silently in production at scale.
/// </summary>
public sealed class StreamingReplayTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    // The replayer's internal page size, which the paging assertions below are about (ADR-0005/0060).
    private const int ReplayPageSize = Replayer.PageSize;

    private static EventData Ev(int n) => new()
    {
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
    };

    // Seeds events 1..n in ONE batch append. These tests are about paging on the read side, and a batch produces
    // the same log as n single appends (EventStoreContractTests.Batch_append_produces_the_same_log_as_appending_
    // the_same_events_one_by_one) without n fsynced transactions.
    private static void Seed(IEventWriter writer, int n) =>
        writer.Append(Enumerable.Range(1, n).Select(Ev).ToList());

    // Envelopes 1..n for an in-memory log; payload n = the sequence, so the fold of 1..k sums to k(k+1)/2.
    private static List<EventEnvelope> Envelopes(int n) => Enumerable.Range(1, n)
        .Select(i => new EventEnvelope
        {
            Id = i.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Sequence = i,
            OccurredAt = Origin,
            StreamId = "s",
            Kind = "test.n.v1",
            Payload = $$"""{"n":{{i}}}""",
            SchemaVersion = 1,
        })
        .ToList();

    private static IEnumerable<long> Sequences(int from, int to) =>
        Enumerable.Range(from, to - from + 1).Select(i => (long)i);

    // An IEventLog that records how its two read overloads are exercised, over a fixed backing log. Lets a
    // test prove the replayer paged (many bounded ReadFrom(after, limit) calls) and NEVER reached for the
    // unbounded ReadFrom(after) materializer.
    private sealed class SpyEventLog(IEventLog inner) : IEventLog
    {
        private readonly List<(long After, int Limit)> _boundedReads = [];

        public int UnboundedReads { get; private set; }

        /// <summary>Every bounded read, in call order, as its (afterSequence, limit) arguments.</summary>
        public IReadOnlyList<(long After, int Limit)> BoundedReads => _boundedReads;

        /// <summary>The cursors of the full-page reads the fold issued (a limit-1 probe read is not a page).</summary>
        public IEnumerable<long> PageCursors => _boundedReads.Where(r => r.Limit == ReplayPageSize).Select(r => r.After);

        public long LastSequence => inner.LastSequence;

        public IReadOnlyList<EventEnvelope> ReadFrom(long afterSequence = 0)
        {
            UnboundedReads++;
            return inner.ReadFrom(afterSequence);
        }

        public IReadOnlyList<EventEnvelope> ReadFrom(long afterSequence, int limit)
        {
            _boundedReads.Add((afterSequence, limit));
            return inner.ReadFrom(afterSequence, limit);
        }

        public IReadOnlyList<EventEnvelope> ReadStream(string streamId, long afterSequence = 0) => inner.ReadStream(streamId, afterSequence);
        public IReadOnlyList<EventEnvelope> ReadLatest(int count) => inner.ReadLatest(count);
        public IReadOnlyList<EventEnvelope> ReadByCorrelation(string correlationId) => inner.ReadByCorrelation(correlationId);
        public EventEnvelope? ReadById(string id) => inner.ReadById(id);
        public long StreamVersion(string streamId) => inner.StreamVersion(streamId);
    }

    [Fact]
    public void Rebuild_pages_through_the_bounded_read_and_never_materializes_the_whole_log()
    {
        // N well beyond the internal page size (1000): a single unbounded read would pull all of these at once;
        // a paged loop issues many bounded reads and zero unbounded ones.
        const int n = 4500;
        var spy = new SpyEventLog(new ListEventLog(Envelopes(n)));

        var projection = new SummingProjection();
        new Replayer(spy).Rebuild(projection);

        // Correct fold: sum 1..n, every sequence applied once, in order.
        projection.Sum.Should().Be((long)n * (n + 1) / 2);
        projection.Position.Should().Be(n);
        projection.AppliedSequences.Should().Equal(Sequences(1, n));

        // Mechanism: the replayer NEVER touched the unbounded materializer, and paged in fixed windows: four full
        // pages and a short tail of 500, which ends the fold. A regression to ReadFrom(0) would flip UnboundedReads.
        spy.UnboundedReads.Should().Be(0, "full replay must page, not materialize the whole log");
        spy.PageCursors.Should().Equal(0L, 1000L, 2000L, 3000L, 4000L);
        spy.BoundedReads.Should().OnlyContain(r => r.Limit <= ReplayPageSize, "each page is a fixed bounded window");
    }

    [Fact]
    public void Rebuild_of_a_log_that_is_an_exact_multiple_of_the_page_size_ends_on_one_empty_read()
    {
        // The last page is full, so the fold cannot tell it was the last: it reads once more, gets an empty page,
        // and stops. Every event is folded exactly once, and no page is read twice.
        const int n = 2 * ReplayPageSize;
        var spy = new SpyEventLog(new ListEventLog(Envelopes(n)));

        var projection = new SummingProjection();
        new Replayer(spy).Rebuild(projection);

        projection.AppliedSequences.Should().Equal(Sequences(1, n));
        spy.PageCursors.Should().Equal(0L, ReplayPageSize, n);
    }

    [Fact]
    public void Rebuild_to_a_target_on_a_page_boundary_folds_exactly_through_the_target()
    {
        // The target is the last event of the first full page: the fold must take all of that page and nothing of
        // the next, which it learns only by reading the next page's first event.
        var spy = new SpyEventLog(new ListEventLog(Envelopes(2 * ReplayPageSize)));

        var projection = new SummingProjection();
        new Replayer(spy).Rebuild(projection, throughSequence: ReplayPageSize);

        projection.Position.Should().Be(ReplayPageSize);
        projection.AppliedSequences.Should().Equal(Sequences(1, ReplayPageSize));
    }

    [Fact]
    public void Rebuild_to_a_sequence_inside_a_page_stops_at_the_target()
    {
        // Target falls inside the first page (< pageSize): folding stops exactly at it, applying nothing past
        // the target even though the page read returned more.
        var spy = new SpyEventLog(new ListEventLog(Envelopes(50)));

        var projection = new SummingProjection();
        new Replayer(spy).Rebuild(projection, throughSequence: 10);

        projection.Sum.Should().Be(55); // 1+..+10
        projection.Position.Should().Be(10);
        projection.AppliedSequences.Should().Equal(Sequences(1, 10));
        spy.UnboundedReads.Should().Be(0);
    }

    [Fact]
    public void Rebuild_of_a_large_log_matches_the_whole_log_fold_exactly()
    {
        // The faithful-output check against a real store: a paged rebuild over N >> pageSize must equal a
        // manual fold over the materialized log, event-for-event.
        const int n = 3300;
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        Seed(fixture.Store, n);

        var manual = new SummingProjection();
        foreach (var e in fixture.Store.ReadFrom(0))
            manual.Apply(e);

        var paged = new SummingProjection();
        new Replayer(fixture.Store).Rebuild(paged);

        paged.Sum.Should().Be(manual.Sum);
        paged.Position.Should().Be(manual.Position);
        paged.AppliedSequences.Should().Equal(manual.AppliedSequences);
    }

    [Fact]
    public void ArchiveSegment_of_a_large_range_round_trips_to_the_exact_events()
    {
        // The cold-archive export streams pages into the zstd writer. Over a range spanning many pages the
        // re-read archive must equal the live events for that range, byte-for-byte per envelope and in order,
        // which proves the page seams lose or repeat nothing and EventCount is counted right.
        const int n = 2700;
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        Seed(fixture.Store, n);

        var expected = fixture.Store.ReadFrom(0); // full range == [1, n]

        var result = fixture.Store.Maintenance.ArchiveSegment(1, n);

        result.EventCount.Should().Be(n, "every event in the range is streamed and counted");
        result.FromSequence.Should().Be(1);
        result.ToSequence.Should().Be(n);
        result.FileBytes.Should().BeGreaterThan(0, "the on-disk compressed size is captured after flush");
        File.Exists(result.Path).Should().BeTrue();

        var read = SegmentArchive.Read(result.Path);
        read.Should().BeEquivalentTo(expected, o => o.WithStrictOrdering());
    }

    [Fact]
    public void ArchiveSegment_of_a_sub_range_streams_only_that_range()
    {
        // Paging must respect the closed [from, to] bound — not run off the end of the log. Archive a middle
        // slice that itself spans multiple pages and confirm exactly that slice comes back.
        const int n = 2500;
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        Seed(fixture.Store, n);

        var expected = fixture.Store.ReadFrom(0).Where(e => e.Sequence is >= 500 and <= 1800).ToList();

        var result = fixture.Store.Maintenance.ArchiveSegment(500, 1800);

        result.EventCount.Should().Be(expected.Count).And.Be(1301);
        SegmentArchive.Read(result.Path).Should().BeEquivalentTo(expected, o => o.WithStrictOrdering());
    }
}
