using System.Collections.Concurrent;
using Metatron.Diagnostics;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Sink discipline (ADR-0002 #3, bounded per ADR-0041): <see cref="ChannelEventSink"/>
/// .Append is non-blocking and never throws; the background writer drains in order; a failing writer degrades,
/// not crashes; and the channel is BOUNDED — under sustained backpressure a full queue drops-and-reports rather
/// than growing without bound or blocking the producer. The sink is best-effort/capture-only, NOT lossless.
/// </summary>
public sealed class ChannelEventSinkTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int i) => new()
    {
        StreamId = "s",
        Kind = "k.v1",
        Payload = $$"""{"i":{{i}}}""",
        SchemaVersion = 1,
    };

    [Fact]
    public async Task Appends_under_capacity_all_drain_in_order()
    {
        // Below the bound, with a keeping-up writer, nothing is dropped and order is preserved — the normal,
        // un-overloaded path. (Not a lossless guarantee; see the bounded-degrade test for the overload path.)
        var writer = new InMemoryEventWriter();
        await using (var sink = new ChannelEventSink(writer))
        {
            for (var i = 0; i < 100; i++)
                sink.Append(Data(i));
        }

        writer.Events.Should().HaveCount(100);
        writer.Events.Select(e => e.Payload)
            .Should().Equal(Enumerable.Range(0, 100).Select(i => $$"""{"i":{{i}}}"""));
    }

    [Fact]
    public async Task Append_never_throws_and_writer_failures_degrade_without_crashing()
    {
        var degradations = new ConcurrentBag<DegradationOccurred>();
        await using (var sink = new ChannelEventSink(new ThrowingEventWriter(), d => degradations.Add(d)))
        {
            for (var i = 0; i < 5; i++)
                sink.Append(Data(i)); // must not throw despite every write failing
        }

        degradations.Should().HaveCount(5);
        degradations.Should().OnlyContain(d => d.Component == nameof(ChannelEventSink));
        degradations.Should().OnlyContain(d => d.Reason == "simulated writer failure",
            "a writer failure is reported with the writer's own message, so the consumer sees the real cause");
    }

    [Fact]
    public async Task A_full_bounded_queue_drops_and_reports_instead_of_blocking_or_growing_unbounded()
    {
        // The channel is bounded (ADR-0041), so when the durable writer cannot keep up the queue fills and further
        // Appends must DROP-AND-REPORT (via the degradation callback) rather than block the producer or grow
        // memory without bound. Drive it with a writer stalled on a gate so the drainer cannot empty the queue,
        // and a tiny capacity so a handful of appends overflow it.
        using var release = new ManualResetEventSlim(initialState: false);
        var writer = new BlockingEventWriter(release);
        var degradations = new ConcurrentBag<DegradationOccurred>();

        const int capacity = 2;
        const int overflow = 50;
        await using (var sink = new ChannelEventSink(writer, d => degradations.Add(d), capacity: capacity))
        {
            try
            {
                // Append one event first so the drainer pulls it and BLOCKS inside the stalled writer — only
                // then can the bounded queue fill (otherwise the drainer keeps emptying it and nothing overflows).
                sink.Append(Data(0));
                // Generous wait: the drainer runs on the thread pool, which a saturated parallel suite can starve,
                // so it can take well past a few seconds to first enter the writer (the deadline only bounds a
                // genuine failure; a healthy run returns the instant the drainer enters).
                writer.EnteredAppend.Wait(Waits.HangCeiling).Should().BeTrue("the drainer should be blocked in the writer");

                // Now flood past the capacity. Each Append must return without blocking and never throw. The flood
                // runs off the test thread under a ceiling, so an Append that blocked fails this test instead of
                // hanging the run.
                var flood = Task.Run(() =>
                {
                    for (var i = 1; i <= capacity + overflow; i++)
                        sink.Append(Data(i));
                });
                (await Task.WhenAny(flood, Task.Delay(Waits.HangCeiling))).Should().BeSameAs(flood,
                    "Append must never block the producer, even when the queue is full");
                await flood;

                // The drainer holds event 0 and the queue holds events 1 and 2, so exactly the other 50 are dropped,
                // each reported with the full-queue cause: the loss is observable, never silent.
                degradations.Should().HaveCount(overflow, "every append past the bound is dropped and reported once");
                degradations.Should().OnlyContain(d => d.Component == nameof(ChannelEventSink));
                degradations.Should().OnlyContain(d => d.Reason ==
                    "event sink queue is full (capacity 2); dropped a 'k.v1' event on stream 's': the durable writer is not "
                    + "keeping up. This sink is best-effort; for a guaranteed-durable write, append through the synchronous writer.");
            }
            finally
            {
                release.Set(); // let the stalled writer (and the drainer) finish so disposal can complete
            }
        }

        // Disposal drained what the queue accepted: the held event and the two that fitted, in order.
        writer.Payloads.Should().Equal(Data(0).Payload, Data(1).Payload, Data(2).Payload);
    }

    [Fact]
    public async Task An_append_after_disposal_is_reported_as_a_use_after_dispose_not_as_overload()
    {
        // The best-effort sink reports every drop (ADR-0041), and the report must name the real cause: an append after
        // disposal is a lifecycle bug in the caller, a full queue is overload. The two call for different fixes, so
        // reporting a use-after-dispose as "queue is full" would send the consumer tuning capacity for a bug in its
        // shutdown order.
        var reports = new List<DegradationOccurred>();
        var sink = new ChannelEventSink(new InMemoryEventLog(new ManualClock(Origin), new MonotonicIdGenerator()), reports.Add);
        await sink.DisposeAsync();

        sink.Append(new EventData { StreamId = "orders-7", Kind = "order.placed.v1", Payload = "{}", SchemaVersion = 1 });

        reports.Should().ContainSingle().Which.Reason.Should().Be(
            "event sink is disposed; dropped a 'order.placed.v1' event on stream 'orders-7'. Append only while the sink is open.");
    }

    [Fact]
    public async Task A_second_DisposeAsync_is_a_no_op()
    {
        // An explicit DisposeAsync followed by `await using` disposes twice; the second call must return quietly, after
        // the first has flushed everything enqueued.
        var writer = new InMemoryEventWriter();
        var sink = new ChannelEventSink(writer);
        sink.Append(Data(0));
        await sink.DisposeAsync();

        var again = async () => await sink.DisposeAsync();

        await again.Should().NotThrowAsync();
        writer.Events.Should().ContainSingle().Which.Payload.Should().Be(Data(0).Payload);
    }

    [Fact]
    public void Constructor_rejects_a_null_writer()
    {
        var act = () => _ = new ChannelEventSink(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Constructor_rejects_a_non_positive_capacity()
    {
        var act = () => _ = new ChannelEventSink(new InMemoryEventWriter(), capacity: 0);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task Append_rejects_null_data_rather_than_NRE_ing_on_a_never_throws_surface()
    {
        // Append's contract is non-blocking + never-drop-SILENTLY, not accept-null. Without an
        // upfront guard a null enqueues (then faults the drainer) or — when the bounded queue is full — NREs while
        // building the drop-report (dereferencing data.Kind/data.StreamId). A null is a caller contract violation,
        // so fail closed with a typed ArgumentNullException at the door, before either path.
        await using var sink = new ChannelEventSink(new InMemoryEventWriter());
        var act = () => sink.Append(null!);
        act.Should().Throw<ArgumentNullException>("null is a contract violation, not an event to enqueue or drop");
    }

    [Fact]
    public async Task A_throwing_onDegradation_callback_does_not_kill_the_drain_loop()
    {
        // The degrade-don't-crash discipline must apply to the degradation HOOK too. The
        // writer-failure handler invokes onDegradation inside the drain loop; if that consumer callback throws and
        // the invoke is unguarded, the exception escapes the loop, the background drainer dies, and EVERY later
        // append silently never drains (and disposal surfaces the callback's exception). With the invoke wrapped,
        // a bad callback is swallowed and the loop keeps draining.
        var degradationCount = 0;
        var sink = new ChannelEventSink(
            new ThrowingEventWriter(),
            onDegradation: _ =>
            {
                Interlocked.Increment(ref degradationCount);
                throw new InvalidOperationException("hostile degradation callback");
            });

        for (var i = 0; i < 5; i++)
            sink.Append(Data(i)); // every write fails → every event invokes the throwing degradation callback

        var dispose = async () => await sink.DisposeAsync();
        await dispose.Should().NotThrowAsync(
            "a throwing onDegradation callback must not fault the drain loop or surface on disposal");
        degradationCount.Should().Be(5,
            "the drainer survived each throwing callback and processed all five events, not just the first");
    }

    // An IEventWriter whose Append blocks on a gate, so the bounded channel behind the sink can be driven to
    // full while the single drainer is stuck mid-write. Signals when the drainer first enters Append, and records
    // the payload of every append it completes, in order.
    private sealed class BlockingEventWriter(ManualResetEventSlim release) : IEventWriter
    {
        private readonly ConcurrentQueue<string> _payloads = new();
        private long _sequence;

        public ManualResetEventSlim EnteredAppend { get; } = new(initialState: false);

        public IReadOnlyList<string> Payloads => [.. _payloads];

        public EventEnvelope Append(EventData data)
        {
            EnteredAppend.Set();
            release.Wait();
            _payloads.Enqueue(data.Payload);
            var sequence = Interlocked.Increment(ref _sequence);
            return new EventEnvelope
            {
                Id = "evt-" + sequence.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Sequence = sequence,
                OccurredAt = default,
                StreamId = data.StreamId,
                Kind = data.Kind,
                Payload = data.Payload,
                SchemaVersion = data.SchemaVersion,
            };
        }

        public EventEnvelope Append(EventData data, long expectedStreamVersion) => Append(data);

        public IReadOnlyList<EventEnvelope> Append(IReadOnlyList<EventData> batch)
        {
            var envelopes = new EventEnvelope[batch.Count];
            for (var i = 0; i < batch.Count; i++)
                envelopes[i] = Append(batch[i]);
            return envelopes;
        }
    }
}
