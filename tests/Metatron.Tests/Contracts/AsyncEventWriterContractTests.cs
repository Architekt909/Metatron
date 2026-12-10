using CsCheck;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests.Contracts;

/// <summary>
/// An <see cref="IAsyncEventWriter"/> under test (the async, durable, throwing write port a consumer awaits —
/// Metatron ADR-0058/0073), its synchronous twin on the same underlying log (for the async≡sync metamorphic
/// check), and the read port to observe durability — plus the disposable that owns the resources.
/// </summary>
internal interface IAsyncWriterContext : IAsyncDisposable
{
    IAsyncEventWriter AsyncWriter { get; }
    IEventWriter SyncWriter { get; }
    IEventLog Log { get; }
}

/// <summary>
/// Cross-implementation contract for the async durable write port (Metatron ADR-0058/0073). Every invariant is
/// authored ONCE and inherited by <see cref="InMemoryAsyncWriterContractTests"/>,
/// <see cref="SqliteAsyncWriterContractTests"/>, and <see cref="DurableChannelAsyncWriterContractTests"/>, so the
/// three shipping <see cref="IAsyncEventWriter"/> implementations — the in-memory double, the per-op SQLite store,
/// and the long-lived channel writer — can never silently diverge. Each completes only when the event is durably
/// readable, faults with the real exception on failure (never silently drops), preserves the globally monotonic
/// 1-based sequence of the synchronous path, and treats an already-cancelled token as "write nothing". Tests enter
/// only through the public ports.
/// </summary>
public abstract class AsyncEventWriterContractTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Create a fresh, empty async writer driven by the given deterministic clock + id generator.</summary>
    private protected abstract IAsyncWriterContext NewStore(IClock clock, IIdGenerator ids);

    private IAsyncWriterContext NewStore() => NewStore(new ManualClock(Origin), new MonotonicIdGenerator());

    private static EventData Data(int i, string? stream = null) => new()
    {
        StreamId = stream ?? "stream-" + (i % 3),
        Kind = "test.kind.v1",
        Payload = $$"""{"i":{{i}}}""",
        SchemaVersion = 1,
    };

    private static EventData Keyed(string stream, string key, int i = 0) => new()
    {
        StreamId = stream,
        Kind = "test.kind.v1",
        Payload = $$"""{"i":{{i}}}""",
        SchemaVersion = 1,
        IdempotencyKey = key,
    };

    // ─── Durable completion & sequencing ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AppendAsync_completes_only_after_the_event_is_durably_readable()
    {
        await using var ctx = NewStore();

        var env = await ctx.AsyncWriter.AppendAsync(Data(0));

        env.Sequence.Should().Be(1);
        // The task completes happens-after the durable commit, so the event is already readable through the log.
        ctx.Log.ReadFrom().Should().ContainSingle().Which.Sequence.Should().Be(1);
    }

    [Fact]
    public async Task AppendAsync_assigns_a_globally_monotonic_one_based_sequence()
    {
        await using var ctx = NewStore();

        (await ctx.AsyncWriter.AppendAsync(Data(0))).Sequence.Should().Be(1);
        (await ctx.AsyncWriter.AppendAsync(Data(1))).Sequence.Should().Be(2);
        (await ctx.AsyncWriter.AppendAsync(Data(2))).Sequence.Should().Be(3);
        ctx.Log.LastSequence.Should().Be(3);
    }

    [Fact]
    [Trait("Category", "Release")] // 12 s on the Mac, suite of 2026-11-09
    public async Task AppendAsync_single_producer_matches_the_synchronous_Append_event_for_event()
    {
        // Metamorphic determinism (ADR-0058/0073): a single producer awaiting AppendAsync in order produces the
        // SAME log — same sequences, ids, times, every field — as feeding the identical events through the
        // synchronous Append. The async shape never reorders or restamps; the replay oracle is unaffected.
        await using var viaAsync = NewStore();
        await using var viaSync = NewStore();

        var data = Enumerable.Range(0, 20).Select(i => Data(i)).ToList();
        foreach (var d in data)
            await viaAsync.AsyncWriter.AppendAsync(d);
        foreach (var d in data)
            viaSync.SyncWriter.Append(d);

        viaAsync.Log.ReadFrom().Should().BeEquivalentTo(viaSync.Log.ReadFrom(), o => o.WithStrictOrdering());
    }

    // ─── Optimistic concurrency (ADR-0013) ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task AppendAsync_faults_with_ConcurrencyException_on_a_stale_expected_version()
    {
        await using var ctx = NewStore();
        await ctx.AsyncWriter.AppendAsync(Data(0, "s")); // stream "s" now at version 1

        var act = async () => await ctx.AsyncWriter.AppendAsync(Data(1, "s"), expectedStreamVersion: 0);

        (await act.Should().ThrowAsync<ConcurrencyException>())
            .Which.Should().Match<ConcurrencyException>(e =>
                e.StreamId == "s" && e.ExpectedStreamVersion == 0 && e.ActualStreamVersion == 1);
        ctx.Log.LastSequence.Should().Be(1, "a faulted optimistic append leaves no row");
    }

    [Fact]
    public async Task AppendAsync_expected_version_zero_creates_once()
    {
        await using var ctx = NewStore();
        (await ctx.AsyncWriter.AppendAsync(Data(0, "s"), expectedStreamVersion: 0)).Sequence.Should().Be(1);

        var act = async () => await ctx.AsyncWriter.AppendAsync(Data(1, "s"), expectedStreamVersion: 0);
        await act.Should().ThrowAsync<ConcurrencyException>();
    }

    // ─── Batch (ADR-0056) ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AppendAsync_batch_writes_the_whole_batch_contiguously_and_in_order()
    {
        await using var ctx = NewStore();

        var envelopes = await ctx.AsyncWriter.AppendAsync(new[] { Data(0, "a"), Data(1, "b"), Data(2, "a") });

        envelopes.Select(e => e.Sequence).Should().Equal(1L, 2L, 3L);
        envelopes.Select(e => e.StreamId).Should().Equal("a", "b", "a");
        ctx.Log.LastSequence.Should().Be(3);
        ctx.Log.ReadFrom().Should().BeEquivalentTo(envelopes, o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task AppendAsync_of_an_empty_batch_completes_empty_and_writes_nothing()
    {
        await using var ctx = NewStore();

        (await ctx.AsyncWriter.AppendAsync([])).Should().BeEmpty();
        ctx.Log.LastSequence.Should().Be(0, "an empty batch consumes no sequence and writes nothing");
    }

    [Fact]
    public async Task AppendAsync_batch_is_all_or_nothing_when_an_event_is_invalid()
    {
        await using var ctx = NewStore();
        await ctx.AsyncWriter.AppendAsync(Data(0)); // seq 1 — a pre-existing event the failed batch must keep

        var bad = new[]
        {
            Data(1),
            new EventData { StreamId = "s", Kind = "  ", Payload = "{}", SchemaVersion = 1 }, // blank Kind
            Data(2),
        };

        var act = async () => await ctx.AsyncWriter.AppendAsync(bad);

        await act.Should().ThrowAsync<ArgumentException>();
        ctx.Log.LastSequence.Should().Be(1, "a failed batch is all-or-nothing — none of its events are written");
    }

    // ─── Idempotency (ADR-0066) ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AppendAsync_idempotent_retry_returns_the_existing_event_not_a_duplicate()
    {
        await using var ctx = NewStore();
        var first = await ctx.AsyncWriter.AppendAsync(Keyed("s", "req-1", 0));

        // A retry carries the same (stream, key) — it dedups and returns the ORIGINAL event, never a second row.
        var retry = await ctx.AsyncWriter.AppendAsync(Keyed("s", "req-1", 999));

        retry.Sequence.Should().Be(first.Sequence);
        retry.Id.Should().Be(first.Id);
        ctx.Log.LastSequence.Should().Be(1, "the retry is a defined no-op — no second row");
    }

    // ─── Argument guards & cancellation ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AppendAsync_rejects_a_null_event_and_a_null_batch()
    {
        await using var ctx = NewStore();

        var nullData = async () => await ctx.AsyncWriter.AppendAsync((EventData)null!);
        var nullBatch = async () => await ctx.AsyncWriter.AppendAsync((IReadOnlyList<EventData>)null!);

        await nullData.Should().ThrowAsync<ArgumentNullException>();
        await nullBatch.Should().ThrowAsync<ArgumentNullException>();
        ctx.Log.LastSequence.Should().Be(0, "a rejected append writes nothing");
    }

    [Fact]
    public async Task AppendAsync_rejects_a_negative_expected_version()
    {
        await using var ctx = NewStore();
        var act = async () => await ctx.AsyncWriter.AppendAsync(Data(0), expectedStreamVersion: -1);
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public async Task AppendAsync_rejects_a_blank_stream_id_or_kind_and_writes_nothing(string blank)
    {
        await using var ctx = NewStore();
        var badStream = new EventData { StreamId = blank, Kind = "k", Payload = "{}", SchemaVersion = 1 };
        var badKind = new EventData { StreamId = "s", Kind = blank, Payload = "{}", SchemaVersion = 1 };

        var stream = async () => await ctx.AsyncWriter.AppendAsync(badStream);
        var kind = async () => await ctx.AsyncWriter.AppendAsync(badKind);

        (await stream.Should().ThrowAsync<ArgumentException>()).WithMessage("*StreamId must be*");
        (await kind.Should().ThrowAsync<ArgumentException>()).WithMessage("*Kind must be*");
        ctx.Log.LastSequence.Should().Be(0, "a rejected append writes nothing");
    }

    [Fact]
    public async Task AppendAsync_with_an_already_cancelled_token_writes_nothing()
    {
        await using var ctx = NewStore();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = async () => await ctx.AsyncWriter.AppendAsync(Data(0), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        ctx.Log.LastSequence.Should().Be(0, "cancelling before the write means nothing is written");
    }

    // ─── Concurrency invariant ──────────────────────────────────────────────────────────────────────────

    [Trait("Category", "Property")]
    [Fact]
    [Trait("Category", "Release")] // 133 s on the Mac, suite of 2026-11-09
    public async Task Property_concurrent_AppendAsync_yields_one_contiguous_gap_free_sequence()
    {
        // Many AppendAsync calls issued concurrently still collapse to one contiguous run of sequences after the
        // current head, with no gaps or duplicates, and the log's head moves by exactly that many: each
        // implementation serializes the assignment (the per-op store under its write gate / SQLite's write lock;
        // the channel writer through its single drainer; the in-memory log under its gate). Async preserves the
        // determinism the synchronous path guarantees. Bounded N keeps the per-op store's dedicated-thread offload
        // from spawning an unreasonable number of threads per case.
        // Every case runs against one store, reading its head first. The invariant is relative to the head, so a
        // non-empty log proves the same thing as a fresh one, and the cases no longer pay a store creation each.
        // threads:1 runs the cases serially: each case already fans out n concurrent appends internally, so spreading
        // the cases across every core would multiply thread demand for no added coverage and could starve the
        // ThreadPool; serial cases on one store also keep each head read exact. (TestThreadPoolConfig also pre-seeds
        // a high pool floor for the whole run.)
        var ctx = NewStore();
        try
        {
            Gen.Int[1, 12].Sample(n =>
            {
                var head = ctx.Log.LastSequence;
                var tasks = Enumerable.Range(0, n)
                    .Select(i => Task.Run(async () => (await ctx.AsyncWriter.AppendAsync(Data(i))).Sequence))
                    .ToArray();
                Task.WaitAll(tasks);
                return tasks.Select(t => t.Result).OrderBy(s => s)
                        .SequenceEqual(Enumerable.Range(1, n).Select(i => head + i))
                    && ctx.Log.LastSequence == head + n;
            }, threads: 1);
        }
        finally
        {
            await ctx.DisposeAsync();
        }
    }
}

/// <summary>Runs the <see cref="AsyncEventWriterContractTests"/> battery against the in-memory double.</summary>
public sealed class InMemoryAsyncWriterContractTests : AsyncEventWriterContractTests
{
    private sealed class Context(InMemoryEventLog log) : IAsyncWriterContext
    {
        public IAsyncEventWriter AsyncWriter => log;
        public IEventWriter SyncWriter => log;
        public IEventLog Log => log;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask; // nothing to release
    }

    private protected override IAsyncWriterContext NewStore(IClock clock, IIdGenerator ids) =>
        new Context(new InMemoryEventLog(clock, ids));
}

/// <summary>Runs the <see cref="AsyncEventWriterContractTests"/> battery against the real per-op WAL SQLite store.</summary>
public sealed class SqliteAsyncWriterContractTests : AsyncEventWriterContractTests
{
    private sealed class Context(TempEventStore fixture) : IAsyncWriterContext
    {
        public IAsyncEventWriter AsyncWriter => fixture.Store;
        public IEventWriter SyncWriter => fixture.Store;
        public IEventLog Log => fixture.Store;

        // The store's only resource is the temp file; dispose is synchronous, so complete the ValueTask eagerly.
        public ValueTask DisposeAsync()
        {
            fixture.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private protected override IAsyncWriterContext NewStore(IClock clock, IIdGenerator ids) =>
        new Context(new TempEventStore(clock, ids));
}

/// <summary>
/// Runs the <see cref="AsyncEventWriterContractTests"/> battery against the long-lived
/// <see cref="DurableChannelWriter"/> wrapping the SQLite store — proving the channel writer and the per-op store
/// honour the identical async contract.
/// </summary>
public sealed class DurableChannelAsyncWriterContractTests : AsyncEventWriterContractTests
{
    private sealed class Context : IAsyncWriterContext
    {
        private readonly TempEventStore _fixture;
        private readonly DurableChannelWriter _writer;

        public Context(TempEventStore fixture)
        {
            _fixture = fixture;
            _writer = new DurableChannelWriter(fixture.Store);
        }

        public IAsyncEventWriter AsyncWriter => _writer;
        public IEventWriter SyncWriter => _fixture.Store; // the inner store's synchronous path
        public IEventLog Log => _fixture.Store;

        public async ValueTask DisposeAsync()
        {
            await _writer.DisposeAsync();       // drains every enqueued append before the store closes
            _fixture.Dispose();
        }
    }

    private protected override IAsyncWriterContext NewStore(IClock clock, IIdGenerator ids) =>
        new Context(new TempEventStore(clock, ids));
}
