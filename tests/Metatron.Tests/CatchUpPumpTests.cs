using System.Text.Json;
using CsCheck;
using Metatron.Projections;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Catch-up pump + checkpoint store (Metatron ADR-0008): paged catch-up over bounded reads only, a
/// checkpoint persisted per fully-applied page, and crash-safe resume — for a projection with durable
/// state, every event is folded exactly once no matter where a crash lands.
/// </summary>
public sealed class CatchUpPumpTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static InMemoryEventLog NewLog() => new(new ManualClock(Origin), new MonotonicIdGenerator());

    private static void Append(InMemoryEventLog log, params int[] ns)
    {
        foreach (var n in ns)
            log.Append(new EventData { StreamId = "s", Kind = "test.n.v1", Payload = $$"""{"n":{{n}}}""", SchemaVersion = 1 });
    }

    [Fact]
    public void Pumps_to_head_and_persists_the_checkpoint()
    {
        var log = NewLog();
        Append(log, 1, 2, 3, 4, 5);
        var checkpoints = new InMemoryCheckpointStore();
        var projection = new SummingProjection();

        var position = new CatchUpPump(log, checkpoints, pageSize: 2).RunToHead(projection);

        position.Should().Be(5);
        projection.Sum.Should().Be(15);
        projection.AppliedSequences.Should().Equal(1, 2, 3, 4, 5);
        checkpoints.GetPosition(projection.Name).Should().Be(5);
    }

    [Fact]
    public void A_fresh_pump_over_the_same_checkpoint_applies_only_new_events()
    {
        var log = NewLog();
        Append(log, 1, 2, 3);
        var checkpoints = new InMemoryCheckpointStore();
        var projection = new SummingProjection();
        new CatchUpPump(log, checkpoints, pageSize: 2).RunToHead(projection);

        Append(log, 10, 20);
        // A brand-new pump instance (a "restart"): the checkpoint store is the durable cursor.
        var position = new CatchUpPump(log, checkpoints, pageSize: 2).RunToHead(projection);

        position.Should().Be(5);
        projection.Sum.Should().Be(36);
        projection.AppliedSequences.Should().Equal(1, 2, 3, 4, 5); // no event applied twice
    }

    [Fact]
    public void Reads_only_bounded_pages_never_the_whole_log()
    {
        var inner = NewLog();
        Append(inner, 1, 2, 3, 4, 5, 6, 7);
        var log = new BoundedOnlyLog(inner);
        var projection = new SummingProjection();

        new CatchUpPump(log, new InMemoryCheckpointStore(), pageSize: 3).RunToHead(projection);

        projection.Sum.Should().Be(28);
        log.Limits.Should().OnlyContain(limit => limit == 3); // memory bounded by page size (ADR-0008)
    }

    [Fact]
    public void Crash_mid_page_keeps_the_checkpoint_at_the_last_full_page_and_resume_folds_each_event_exactly_once()
    {
        var log = NewLog();
        Append(log, 1, 2, 3, 4, 5);
        var checkpoints = new InMemoryCheckpointStore();
        // Crashes when asked to apply its 4th event — mid-way through the second page of two.
        var projection = new CrashOnceProjection(crashBeforeApplyingCount: 3);
        var pump = new CatchUpPump(log, checkpoints, pageSize: 2);

        var run = () => pump.RunToHead(projection);
        run.Should().Throw<InvalidOperationException>().WithMessage("simulated crash");

        // The checkpoint never advances past a fully-applied page: page (1,2) landed, page (3,4) did not.
        checkpoints.GetPosition(projection.Name).Should().Be(2);
        projection.Applied.Should().Equal(1, 2, 3); // event 3 applied but not yet checkpointed

        // Resume: the cursor is max(checkpoint, projection.Position), so event 3 is NOT re-applied.
        pump.RunToHead(projection).Should().Be(5);
        projection.Applied.Should().Equal(1, 2, 3, 4, 5);
        projection.Sum.Should().Be(15);
        checkpoints.GetPosition(projection.Name).Should().Be(5);
    }

    [Fact]
    public void An_already_current_projection_writes_no_checkpoint()
    {
        var inner = NewLog();
        Append(inner, 1, 2);
        var log = new BoundedOnlyLog(inner);
        var checkpoints = new CountingCheckpointStore();
        var projection = new SummingProjection();
        var pump = new CatchUpPump(log, checkpoints, pageSize: 2);
        pump.RunToHead(projection);
        var writesAfterCatchUp = checkpoints.Writes;
        var readsAfterCatchUp = log.Limits.Count;

        pump.RunToHead(projection);

        checkpoints.Writes.Should().Be(writesAfterCatchUp); // nothing new ⇒ no checkpoint churn
        (log.Limits.Count - readsAfterCatchUp).Should().Be(1, "a current projection costs one page read, which comes back empty");
        projection.Sum.Should().Be(3, "the second run applied nothing");
    }

    [Fact]
    public void A_pre_cancelled_token_applies_nothing()
    {
        var log = NewLog();
        Append(log, 1, 2, 3);
        var checkpoints = new InMemoryCheckpointStore();
        var projection = new SummingProjection();
        var pump = new CatchUpPump(log, checkpoints, pageSize: 2);

        var run = () => pump.RunToHead(projection, new CancellationToken(canceled: true));

        run.Should().Throw<OperationCanceledException>();
        projection.AppliedSequences.Should().BeEmpty(); // checked before the first page
        checkpoints.GetPosition(projection.Name).Should().Be(0);
    }

    [Fact]
    public void Cancelling_between_pages_stops_before_the_next_page_and_keeps_the_checkpoint_at_the_last_full_page()
    {
        // The token is cancelled while the first page (events 1 and 2) is being applied. That page finishes and is
        // checkpointed; the pump then sees the cancellation before reading the next page.
        var log = NewLog();
        Append(log, 1, 2, 3, 4, 5);
        var checkpoints = new InMemoryCheckpointStore();
        using var cancellation = new CancellationTokenSource();
        var projection = new CancelAfterProjection(new SummingProjection(), cancelAfterSequence: 2, cancellation);
        var pump = new CatchUpPump(log, checkpoints, pageSize: 2);

        var run = () => pump.RunToHead(projection, cancellation.Token);

        run.Should().Throw<OperationCanceledException>();
        projection.Inner.AppliedSequences.Should().Equal(1, 2);
        checkpoints.GetPosition(projection.Name).Should().Be(2, "the checkpoint stays at the last fully-applied page");
    }

    [Fact]
    public void Constructor_rejects_null_dependencies_and_non_positive_page_sizes()
    {
        var log = NewLog();
        var checkpoints = new InMemoryCheckpointStore();

        ((Action)(() => _ = new CatchUpPump(null!, checkpoints))).Should().Throw<ArgumentNullException>();
        ((Action)(() => _ = new CatchUpPump(log, null!))).Should().Throw<ArgumentNullException>();
        ((Action)(() => _ = new CatchUpPump(log, checkpoints, pageSize: 0))).Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void RunToHead_rejects_a_null_projection()
    {
        var pump = new CatchUpPump(NewLog(), new InMemoryCheckpointStore());
        var act = () => pump.RunToHead(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void A_projection_ahead_of_a_stale_checkpoint_heals_it_when_no_new_pages_arrive()
    {
        var log = NewLog();
        Append(log, 1, 2, 3, 4);
        var checkpoints = new CountingCheckpointStore();
        checkpoints.SetPosition("test.sum", 2); // the store is STALE — behind the projection's real position
        var projection = new SummingProjection();
        new Replayer(log).Rebuild(projection); // projection.Position = 4, ahead of the checkpoint
        var writesBefore = checkpoints.Writes;

        var position = new CatchUpPump(log, checkpoints, pageSize: 2).RunToHead(projection);

        // No new pages to fold, but the checkpoint was behind the projection: the pump heals it to the true
        // cursor exactly once (guards the `position > persisted` heal — a flipped comparison would leave it stale).
        position.Should().Be(4);
        checkpoints.GetPosition("test.sum").Should().Be(4);
        (checkpoints.Writes - writesBefore).Should().Be(1, "the stale checkpoint is healed with exactly one write");
    }

    [Fact]
    public void A_volatile_projection_behind_its_checkpoint_fails_loud_rather_than_silently_skipping_events()
    {
        var log = NewLog();
        Append(log, 1, 2, 3, 4, 5);
        var checkpoints = new InMemoryCheckpointStore();
        checkpoints.SetPosition("test.sum", 3);    // the checkpoint persisted to 3...
        var projection = new SummingProjection();  // ...but a VOLATILE projection restarted empty (Position 0)

        // Resuming from the checkpoint would silently skip events 1..3 and serve a wrong view. Refuse loudly.
        var run = () => new CatchUpPump(log, checkpoints, pageSize: 2).RunToHead(projection);
        run.Should().Throw<InvalidOperationException>("a projection behind its checkpoint must fail loud, never skip events")
            .WithMessage("*behind its checkpoint*");
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Property_crash_anywhere_then_resume_folds_each_event_exactly_once()
    {
        // Invariant (ADR-0008): for ANY event list, page size, and crash point, pump + resume applies each
        // event exactly once in order, ends with checkpoint == head, and matches the plain full fold.
        var gen =
            from ns in Gen.Int[0, 50].List[0, 40]
            from pageSize in Gen.Int[1, 7]
            from crashSeed in Gen.Int[0, 1000]
            select (ns, pageSize, crashSeed);

        gen.Sample(t =>
        {
            var (ns, pageSize, crashSeed) = t;
            var log = NewLog();
            Append(log, [.. ns]);

            var projection = new CrashOnceProjection(crashBeforeApplyingCount: ns.Count == 0 ? 0 : crashSeed % (ns.Count + 1));
            var checkpoints = new InMemoryCheckpointStore();
            var pump = new CatchUpPump(log, checkpoints, pageSize);

            try
            {
                pump.RunToHead(projection);
            }
            catch (InvalidOperationException)
            {
                // the simulated crash; state and checkpoint are whatever survived it
            }

            pump.RunToHead(projection);

            return projection.Applied.SequenceEqual(Enumerable.Range(1, ns.Count).Select(i => (long)i))
                && projection.Sum == ns.Sum(x => (long)x)
                && checkpoints.GetPosition(projection.Name) == ns.Count
                && projection.Position == ns.Count;
        });
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Property_crash_anywhere_then_resume_on_a_real_sqlite_store_folds_each_event_exactly_once()
    {
        // The SAME ADR-0008 invariant as the in-memory property above, but driven through the REAL
        // SqliteEventStore + SqliteCheckpointStore, so the pump's resume runs against the SQLite checkpoint SQL
        // (its read, its upsert, and its reads through the store's gates), not just the store-agnostic pump
        // algorithm the in-memory double covers. For any event list, page size, and crash point: pump + resume
        // applies each event exactly once in order, ends with the persisted checkpoint == head, and matches the plain
        // full fold. The database is ":memory:", which the factory serves on ONE connection (reads run on the writer's
        // connection), so this proves the pump and the checkpoint SQL on that one connection. It cannot show that the
        // checkpoint was committed where a separate connection reads it: a checkpoint visible to its own connection but
        // never committed would still read back here. Cross-connection durability, a file closed and reopened between
        // two pump runs, is SqliteCheckpointStoreTests.Pump_over_sqlite_resumes_across_reopen_without_reapplying_events.
        var gen =
            from ns in Gen.Int[0, 50].List[0, 25]
            from pageSize in Gen.Int[1, 7]
            from crashSeed in Gen.Int[0, 1000]
            select (ns, pageSize, crashSeed);

        gen.Sample(t =>
        {
            var (ns, pageSize, crashSeed) = t;
            var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = ":memory:" });
            using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
            foreach (var n in ns)
                store.Append(new EventData { StreamId = "s", Kind = "test.n.v1", Payload = $$"""{"n":{{n}}}""", SchemaVersion = 1 });

            var checkpoints = new SqliteCheckpointStore(store);
            var projection = new CrashOnceProjection(crashBeforeApplyingCount: ns.Count == 0 ? 0 : crashSeed % (ns.Count + 1));
            var pump = new CatchUpPump(store, checkpoints, pageSize);

            try { pump.RunToHead(projection); }
            catch (InvalidOperationException) { /* the simulated crash; the checkpoint is whatever SQLite holds */ }

            pump.RunToHead(projection);

            return projection.Applied.SequenceEqual(Enumerable.Range(1, ns.Count).Select(i => (long)i))
                && projection.Sum == ns.Sum(x => (long)x)
                && checkpoints.GetPosition(projection.Name) == ns.Count
                && projection.Position == ns.Count;
        });
    }

    /// <summary>Delegates to an inner log but fails the test on any unbounded read — the pump must page.</summary>
    private sealed class BoundedOnlyLog(IEventLog inner) : IEventLog
    {
        public List<int> Limits { get; } = [];

        public long LastSequence => inner.LastSequence;

        public IReadOnlyList<EventEnvelope> ReadFrom(long afterSequence = 0) =>
            throw new InvalidOperationException("Unbounded read — the pump must use bounded pages.");

        public IReadOnlyList<EventEnvelope> ReadFrom(long afterSequence, int limit)
        {
            Limits.Add(limit);
            return inner.ReadFrom(afterSequence, limit);
        }

        public IReadOnlyList<EventEnvelope> ReadStream(string streamId, long afterSequence = 0) =>
            inner.ReadStream(streamId, afterSequence);

        public IReadOnlyList<EventEnvelope> ReadLatest(int count) => inner.ReadLatest(count);

        public IReadOnlyList<EventEnvelope> ReadByCorrelation(string correlationId) => inner.ReadByCorrelation(correlationId);

        public EventEnvelope? ReadById(string id) => inner.ReadById(id);

        public long StreamVersion(string streamId) => inner.StreamVersion(streamId);
    }

    /// <summary>A summing projection that throws once, just before applying its Nth event — a simulated crash.</summary>
    private sealed class CrashOnceProjection(int crashBeforeApplyingCount) : IProjection
    {
        private bool _crashed;

        public string Name => "test.crash";

        public long Position { get; private set; }

        public long Sum { get; private set; }

        public List<long> Applied { get; } = [];

        public void Reset()
        {
            Position = 0;
            Sum = 0;
            Applied.Clear();
        }

        public void Apply(EventEnvelope @event)
        {
            if (!_crashed && Applied.Count == crashBeforeApplyingCount)
            {
                _crashed = true;
                throw new InvalidOperationException("simulated crash");
            }

            using var doc = JsonDocument.Parse(@event.Payload);
            Sum += doc.RootElement.GetProperty("n").GetInt64();
            Position = @event.Sequence;
            Applied.Add(@event.Sequence);
        }
    }

    /// <summary>A projection that cancels a token right after applying a given event, so a test can cancel mid-run.</summary>
    private sealed class CancelAfterProjection(SummingProjection inner, long cancelAfterSequence, CancellationTokenSource cancellation)
        : IProjection
    {
        public SummingProjection Inner => inner;

        public string Name => inner.Name;

        public long Position => inner.Position;

        public void Reset() => inner.Reset();

        public void Apply(EventEnvelope @event)
        {
            inner.Apply(@event);
            if (@event.Sequence == cancelAfterSequence)
                cancellation.Cancel();
        }
    }

    /// <summary>Counts writes so tests can assert how often the pump writes the checkpoint.</summary>
    private sealed class CountingCheckpointStore : ICheckpointStore
    {
        private readonly InMemoryCheckpointStore _inner = new();

        public int Writes { get; private set; }

        public long GetPosition(string projectionName) => _inner.GetPosition(projectionName);

        public void SetPosition(string projectionName, long position)
        {
            Writes++;
            _inner.SetPosition(projectionName, position);
        }
    }
}
