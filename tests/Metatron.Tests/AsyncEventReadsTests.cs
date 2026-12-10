using CsCheck;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Async streaming reads (Metatron ADR-0058) over bounded internal paging (Metatron ADR-0060):
/// <c>ReadFromAsync</c> / <c>ReadStreamAsync</c> / <c>ReadByCorrelationAsync</c> stream exactly the same events as
/// their synchronous twins, in order, while never materializing more than one page — so a cold million-event fold
/// stays memory-bounded — and each stream is the log as of its first page.
/// </summary>
public sealed class AsyncEventReadsTests(AsyncEventReadsTests.SharedLog shared) : IClassFixture<AsyncEventReadsTests.SharedLog>
{
    private const int PageSize = SqliteEventStore.StreamingReadPageSize;

    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    // Round-robin over three streams and three correlations, so each stream and each correlation of the shared log
    // spans more than one page on its own.
    private static EventData Data(int i, string? stream = null) => new()
    {
        StreamId = stream ?? "s-" + (i % 3),
        Kind = "test.kind.v1",
        Payload = $$"""{"i":{{i}}}""",
        SchemaVersion = 1,
        CorrelationId = "c-" + (i % 3),
    };

    /// <summary>
    /// One multi-page log shared by every test that only reads it, so the class seeds it once. Three full pages and
    /// a five-event tail: the pager's state after a page is just its cursor, so full page, full page, short tail
    /// covers every transition a longer log would repeat.
    /// </summary>
    public sealed class SharedLog : IDisposable
    {
        public const int EventCount = (3 * PageSize) + 5;

        private readonly TempEventStore _fixture = new(new ManualClock(Origin), new MonotonicIdGenerator());

        public SharedLog() => _fixture.Store.Append(Enumerable.Range(0, EventCount).Select(i => Data(i)).ToList());

        public SqliteEventStore Store => _fixture.Store;

        public void Dispose() => _fixture.Dispose();
    }

    private static async Task<List<EventEnvelope>> CollectAsync(IAsyncEnumerable<EventEnvelope> source)
    {
        var list = new List<EventEnvelope>();
        await foreach (var @event in source)
            list.Add(@event);
        return list;
    }

    // ─── Bounded internal paging (ADR-0060) ────────────────────────────────────────────────────────────

    [Fact]
    public void ReadFromPages_never_materializes_more_than_one_page_and_covers_the_whole_log()
    {
        var pages = shared.Store.ReadFromPages(0).ToList();

        // Exactly full pages then the tail: a pager that returned smaller pages (more round trips) or one page of
        // everything (unbounded memory) fails here, not only one that lost or repeated an event.
        pages.Select(p => p.Count).Should().Equal(PageSize, PageSize, PageSize, SharedLog.EventCount - (3 * PageSize));
        pages.SelectMany(p => p).Select(e => e.Sequence)
            .Should().Equal(Enumerable.Range(1, SharedLog.EventCount).Select(i => (long)i));
    }

    // ─── ReadFromAsync (ADR-0058) ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ReadFromAsync_streams_the_same_events_as_ReadFrom_across_many_pages()
    {
        const int n = SharedLog.EventCount;

        var streamed = await CollectAsync(shared.Store.ReadFromAsync());
        streamed.Should().BeEquivalentTo(shared.Store.ReadFrom(), o => o.WithStrictOrdering());

        var fromMid = await CollectAsync(shared.Store.ReadFromAsync(afterSequence: n - 3));
        fromMid.Select(e => e.Sequence).Should().Equal(n - 2, n - 1, n);
    }

    [Fact]
    public async Task ReadFromAsync_honors_cancellation_at_a_page_boundary()
    {
        using var cts = new CancellationTokenSource();
        var seen = 0;
        var act = async () =>
        {
            await foreach (var _ in shared.Store.ReadFromAsync(cancellationToken: cts.Token))
            {
                seen++;
                if (seen == PageSize) // first page delivered; cancel before the next
                    await cts.CancelAsync();
            }
        };

        await act.Should().ThrowAsync<OperationCanceledException>();
        // The token is checked before every page, so the stream stops exactly at the boundary: no event of the second
        // page is delivered.
        seen.Should().Be(PageSize);
    }

    [Fact]
    public async Task ReadFromAsync_is_the_log_as_of_its_first_page_so_later_appends_are_excluded()
    {
        // Its own store: this test appends. One full page plus one event, so a second page is read after the append.
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        const int n = PageSize + 1;
        fixture.Store.Append(Enumerable.Range(0, n).Select(i => Data(i)).ToList());

        var streamed = new List<long>();
        await foreach (var @event in fixture.Store.ReadFromAsync())
        {
            if (streamed.Count == 0)
                fixture.Store.Append(Enumerable.Range(n, 5).Select(i => Data(i)).ToList()); // lands mid-enumeration
            streamed.Add(@event.Sequence);
        }

        streamed.Should().Equal(Enumerable.Range(1, n).Select(i => (long)i), "the upper bound is the head captured on the first page");
        fixture.Store.LastSequence.Should().Be(n + 5, "the appends did land; the stream just does not include them");
    }

    // ─── ReadStreamAsync (ADR-0058) ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ReadStreamAsync_streams_only_that_stream_in_order_across_pages()
    {
        // "s-0" holds a third of the shared log, more than one page on its own: sparse stream paging.
        var streamed = await CollectAsync(shared.Store.ReadStreamAsync("s-0"));

        streamed.Should().BeEquivalentTo(shared.Store.ReadStream("s-0"), o => o.WithStrictOrdering());
        streamed.Should().HaveCountGreaterThan(PageSize);
        streamed.Should().OnlyContain(e => string.Equals(e.StreamId, "s-0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadStreamAsync_treats_a_non_zero_cursor_as_an_exclusive_lower_bound()
    {
        // The cursor is the stream's second event, so exactly one full page of the stream lies after it: the pager
        // reads that page, then one more read that comes back empty. The cursor event itself is excluded.
        var stream = shared.Store.ReadStream("s-0");
        stream.Should().HaveCount(PageSize + 2, "the shared log gives s-0 every third of its events");
        var cursor = stream[1].Sequence;

        var streamed = await CollectAsync(shared.Store.ReadStreamAsync("s-0", afterSequence: cursor));

        streamed.Should().BeEquivalentTo(stream.Where(e => e.Sequence > cursor), o => o.WithStrictOrdering());
        streamed.Should().BeEquivalentTo(shared.Store.ReadStream("s-0", cursor), o => o.WithStrictOrdering());
    }

    [Fact]
    public void ReadStreamAsync_rejects_a_null_stream_id_eagerly()
    {
        // Eager (not deferred to first MoveNextAsync): calling the method throws, before any enumeration.
        var act = () => shared.Store.ReadStreamAsync(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    // ─── ReadByCorrelationAsync (ADR-0057) ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task ReadByCorrelationAsync_honors_cancellation_at_a_page_boundary()
    {
        using var cts = new CancellationTokenSource();
        var seen = 0;
        var act = async () =>
        {
            await foreach (var _ in shared.Store.ReadByCorrelationAsync("c-0", cts.Token))
            {
                seen++;
                if (seen == PageSize) // first page of the correlation delivered; cancel before the next
                    await cts.CancelAsync();
            }
        };

        await act.Should().ThrowAsync<OperationCanceledException>();
        seen.Should().Be(PageSize);
    }

    // ─── In-memory double parity (ADR-0058) ────────────────────────────────────────────────────────────

    [Trait("Category", "Property")]
    [Fact]
    public void Property_in_memory_ReadFromAsync_matches_the_synchronous_ReadFrom()
    {
        Gen.Int[0, 4].List[0, 60].Sample(streams =>
        {
            var log = new InMemoryEventLog(new ManualClock(Origin), new MonotonicIdGenerator());
            for (var i = 0; i < streams.Count; i++)
                log.Append(Data(i, "s-" + streams[i]));

            var after = streams.Count / 2;
            var sync = log.ReadFrom(after).Select(e => e.Sequence);
            var asyncSeq = CollectAsync(log.ReadFromAsync(after)).GetAwaiter().GetResult().Select(e => e.Sequence);
            return asyncSeq.SequenceEqual(sync);
        });
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Property_in_memory_ReadStreamAsync_matches_the_synchronous_ReadStream()
    {
        Gen.Int[0, 4].List[0, 60].Sample(streams =>
        {
            var log = new InMemoryEventLog(new ManualClock(Origin), new MonotonicIdGenerator());
            for (var i = 0; i < streams.Count; i++)
                log.Append(Data(i, "s-" + streams[i]));

            var sync = log.ReadStream("s-2").Select(e => e.Sequence);
            var asyncSeq = CollectAsync(log.ReadStreamAsync("s-2")).GetAwaiter().GetResult().Select(e => e.Sequence);
            return asyncSeq.SequenceEqual(sync);
        });
    }
}
