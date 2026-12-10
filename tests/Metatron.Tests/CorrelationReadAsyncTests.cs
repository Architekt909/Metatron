using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// ADR-0057 — the async correlation read port. <c>ReadByCorrelationAsync</c> streams one correlation's events
/// in ascending order, internally paged (ADR-0060) so a large correlation stays memory-bounded, with parity
/// between the SQLite store and the in-memory double. (The synchronous <c>ReadByCorrelation</c>/<c>ReadById</c>
/// ports are proven against both stores in the shared <see cref="Contracts.EventStoreContractTests"/>.)
/// </summary>
public sealed class CorrelationReadAsyncTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int n, string? correlation) => new()
    {
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
        CorrelationId = correlation,
    };

    [Fact]
    public async Task ReadByCorrelationAsync_streams_one_correlation_in_order_across_multiple_pages()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());

        // More than one internal page under "big", interleaved with another correlation. One batch append commits
        // all of it in a single transaction, so the test stays fast.
        const int bigCount = SqliteEventStore.StreamingReadPageSize + 500;
        var batch = new List<EventData>();
        for (var i = 0; i < bigCount; i++)
        {
            batch.Add(Data(i, "big"));
            if (i % 4 == 0)
                batch.Add(Data(i, "other"));
        }
        fixture.Store.Append(batch);

        var streamed = new List<long>();
        await foreach (var @event in fixture.Store.ReadByCorrelationAsync("big"))
        {
            @event.CorrelationId.Should().Be("big");
            streamed.Add(@event.Sequence);
        }

        streamed.Should().HaveCount(bigCount);
        streamed.Should().BeInAscendingOrder();
        // Identical to the synchronous read of the same correlation.
        streamed.Should().Equal(fixture.Store.ReadByCorrelation("big").Select(e => e.Sequence));
    }

    [Fact]
    public async Task ReadByCorrelationAsync_matches_the_in_memory_double()
    {
        var inmemory = new InMemoryEventLog(new ManualClock(Origin), new MonotonicIdGenerator());
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        for (var i = 0; i < 10; i++)
        {
            var data = Data(i, i % 2 == 0 ? "c0" : "c1");
            inmemory.Append(data);
            fixture.Store.Append(data);
        }

        var fromSqlite = new List<long>();
        await foreach (var e in fixture.Store.ReadByCorrelationAsync("c0"))
            fromSqlite.Add(e.Sequence);

        var fromMemory = new List<long>();
        await foreach (var e in inmemory.ReadByCorrelationAsync("c0"))
            fromMemory.Add(e.Sequence);

        fromSqlite.Should().Equal(1L, 3L, 5L, 7L, 9L);
        fromMemory.Should().Equal(fromSqlite);
    }

    [Fact]
    public void ReadByCorrelationAsync_rejects_a_null_correlation_eagerly()
    {
        // Eager (not deferred to enumeration), matching ReadStreamAsync — both stores.
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        ((Action)(() => fixture.Store.ReadByCorrelationAsync(null!))).Should().Throw<ArgumentNullException>();

        var inmemory = new InMemoryEventLog(new ManualClock(Origin), new MonotonicIdGenerator());
        ((Action)(() => inmemory.ReadByCorrelationAsync(null!))).Should().Throw<ArgumentNullException>();
    }
}
