using CsCheck;
using Metatron.Diagnostics;
using Metatron.Projections;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// In-process event notification (Metatron ADR-0015): the notifier delivers a monotonic head watermark
/// to subscribers from a background drainer; hostile subscribers (throwing, blocking) can never fail or
/// block an append; every write path signals after — and only after — a successful durable append; and
/// notifier + catch-up pump compose into "projections stay current without polling".
/// </summary>
public sealed class EventNotifierTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int i) => new()
    {
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{i}}}""",
        SchemaVersion = 1,
    };

    [Fact]
    public async Task Quiesce_blocks_while_a_subscriber_callback_is_in_flight_and_returns_after()
    {
        // Quiesce is the teardown-ordering primitive (ADR-0049) — it must NOT return while a
        // subscriber callback is still running, or a host could dispose a resource the callback is mid-read of. With
        // the callback gated in-flight, Quiesce must block; once the callback returns, Quiesce returns. (A transient
        // read-order race, Quiesce straddling its two field reads while the drainer starts a pass, is not
        // deterministically reproducible: guarding it is a memory-ordering property of the code, and this test locks
        // in the observable contract.)
        using var callbackEntered = new ManualResetEventSlim(false);
        using var releaseCallback = new ManualResetEventSlim(false);
        await using var notifier = new EventNotifier();
        using var subscription = notifier.Subscribe(_ =>
        {
            callbackEntered.Set();
            releaseCallback.Wait(Waits.HangCeiling);
        });

        notifier.NotifyAppended(1);
        callbackEntered.Wait(Waits.HangCeiling).Should().BeTrue("the drainer must enter the subscriber callback");

        // The callback is in flight (blocked). Quiesce must NOT complete while it runs.
        var quiesce = Task.Run(notifier.Quiesce);
        await Task.Delay(Waits.BlockedProbe);
        quiesce.IsCompleted.Should().BeFalse("Quiesce must block while a subscriber callback is in flight");

        // Let the callback finish; Quiesce then returns (WaitAsync throws TimeoutException on a broken build).
        releaseCallback.Set();
        await quiesce.WaitAsync(Waits.HangCeiling);
    }

    [Fact]
    public async Task Delivers_a_monotonic_watermark_and_coalesces_bursts()
    {
        var heads = new List<long>();
        await using var notifier = new EventNotifier();
        using var subscription = notifier.Subscribe(h => { lock (heads) heads.Add(h); });

        for (var i = 1; i <= 50; i++)
            notifier.NotifyAppended(i);
        await notifier.DisposeAsync();

        lock (heads)
        {
            heads.Should().NotBeEmpty().And.BeInAscendingOrder();
            heads[^1].Should().Be(50, "the final head always lands; intermediates may coalesce away");
            heads.Should().OnlyHaveUniqueItems();
        }
    }

    [Fact]
    public async Task Out_of_order_heads_never_regress_the_watermark()
    {
        var heads = new List<long>();
        await using var notifier = new EventNotifier();
        using var subscription = notifier.Subscribe(h => { lock (heads) heads.Add(h); });

        notifier.NotifyAppended(5);
        Waits.Until(() => { lock (heads) return heads.Contains(5); }, "head 5 delivered");
        notifier.NotifyAppended(3); // late, lower — must be ignored
        notifier.NotifyAppended(7);
        await notifier.DisposeAsync();

        lock (heads)
            heads.Should().Equal(5, 7);
    }

    [Fact]
    public async Task A_throwing_subscriber_degrades_and_never_robs_the_others()
    {
        var degradations = new List<DegradationOccurred>();
        var received = new List<long>();
        await using var notifier = new EventNotifier(d => { lock (degradations) degradations.Add(d); });
        using var bad = notifier.Subscribe(_ => throw new InvalidOperationException("hostile"));
        using var good = notifier.Subscribe(h => { lock (received) received.Add(h); });

        notifier.NotifyAppended(1);
        await notifier.DisposeAsync();

        lock (received)
            received.Should().Equal(1);
        lock (degradations)
        {
            // One head, one throwing subscriber: exactly one degradation, carrying the subscriber's own message.
            degradations.Should().ContainSingle().Which.Should().Match<DegradationOccurred>(d =>
                d.Component == nameof(EventNotifier) && d.Reason == "hostile");
        }
    }

    [Fact]
    public async Task A_blocking_subscriber_stalls_delivery_but_never_blocks_appends()
    {
        var delivered = new List<long>();
        using var entered = new ManualResetEventSlim(false);
        using var unblock = new ManualResetEventSlim(false);
        await using var notifier = new EventNotifier();
        using var subscription = notifier.Subscribe(head =>
        {
            lock (delivered)
                delivered.Add(head);
            entered.Set();
            unblock.Wait(Waits.HangCeiling); // blocks the drainer, on purpose
        });
        var log = new InMemoryEventLog(new ManualClock(Origin), new MonotonicIdGenerator(), notifier);

        try
        {
            // Appends must complete unimpeded while the drainer is wedged on the hostile subscriber.
            for (var i = 0; i < 50; i++)
                log.Append(Data(i));
            log.LastSequence.Should().Be(50);

            // The single drainer is parked in the first callback, so nothing after that first head is delivered.
            entered.Wait(Waits.HangCeiling).Should().BeTrue("the drainer enters the blocking subscriber");
            lock (delivered)
                delivered.Should().ContainSingle("delivery stalls behind the blocked subscriber");
        }
        finally
        {
            unblock.Set(); // let the drainer finish so disposal can complete, even when an assertion above failed
        }

        // Released, the drainer catches up to the head it missed.
        Waits.Until(() => { lock (delivered) return delivered.Contains(50); }, "head 50 delivered once the subscriber returns");
    }

    [Fact]
    public async Task Notify_after_disposal_is_a_lost_advisory_never_a_throw()
    {
        var notifier = new EventNotifier();
        await notifier.DisposeAsync();

        var lateNotify = () => notifier.NotifyAppended(9);
        lateNotify.Should().NotThrow();
    }

    [Fact]
    public async Task Unsubscribing_stops_delivery()
    {
        var received = new List<long>();
        await using var notifier = new EventNotifier();
        var subscription = notifier.Subscribe(h => { lock (received) received.Add(h); });

        notifier.NotifyAppended(1);
        Waits.Until(() => { lock (received) return received.Contains(1); }, "head 1 delivered");
        subscription.Dispose();
        notifier.NotifyAppended(2);
        await notifier.DisposeAsync();

        lock (received)
            received.Should().Equal(1);
    }

    [Fact]
    public async Task The_sqlite_store_the_synchronized_writer_and_the_channel_sink_signal_only_successful_appends()
    {
        // Covered next to their own types instead: the SQLite batch append (SqliteAppendEdgeTests), DurableChannelWriter
        // (DurableChannelWriterTests, DurableChannelWriterEdgeTests), and the synchronized writer's expected-version and
        // batch paths (SynchronizedEventWriterNotifyTests).
        var recorder = new RecordingNotifier();

        // SQLite store: plain + guarded appends notify; a failed guarded append does not.
        using (var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator(), notifier: recorder))
        {
            temp.Store.Append(Data(1));
            temp.Store.Append(Data(2), expectedStreamVersion: 1);
            var stale = () => temp.Store.Append(Data(3), expectedStreamVersion: 0);
            stale.Should().Throw<ConcurrencyException>();
            recorder.Heads.Should().Equal(1, 2);
        }

        // Synchronized decorator over a consumer writer.
        recorder.Heads.Clear();
        var writer = new SynchronizedEventWriter(new InMemoryEventWriter(), recorder);
        writer.Append(Data(1));
        recorder.Heads.Should().Equal(1);

        // Channel sink: drained appends notify; degraded writes do not.
        recorder.Heads.Clear();
        var degradations = 0;
        await using (var sink = new ChannelEventSink(new ThrowingEventWriter(), _ => Interlocked.Increment(ref degradations), recorder))
        {
            sink.Append(Data(1));
        }

        degradations.Should().Be(1);
        recorder.Heads.Should().BeEmpty("a degraded write never advances the head");

        recorder.Heads.Clear();
        await using (var sink = new ChannelEventSink(new InMemoryEventWriter(), notifier: recorder))
        {
            sink.Append(Data(1));
            sink.Append(Data(2));
        }

        recorder.Heads.Should().Equal(1, 2);
    }

    [Fact]
    [Trait("Category", "Release")] // 10 s on the Mac, suite of 2026-11-09
    public async Task Notifier_plus_pump_keeps_a_projection_current_without_polling()
    {
        await using var notifier = new EventNotifier();
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator(), notifier: notifier);
        var pump = new CatchUpPump(temp.Store, new InMemoryCheckpointStore(), pageSize: 8);
        var projection = new SummingProjection();
        // THE composition (ADR-0015 + ADR-0008): notify → pump to head → projection current, no poll loop.
        using var subscription = notifier.Subscribe(_ => pump.RunToHead(projection));

        for (var i = 1; i <= 20; i++)
            temp.Store.Append(Data(i));

        Waits.Until(() => projection.Position == 20, "projection pumped to head 20");
        projection.AppliedSequences.Should().Equal(Enumerable.Range(1, 20).Select(i => (long)i));
    }

    [Fact]
    public async Task Subscribe_rejects_a_null_callback()
    {
        await using var notifier = new EventNotifier();
        var act = () => notifier.Subscribe(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task A_fresh_notifier_has_no_phantom_subscriber_so_a_clean_delivery_never_degrades()
    {
        var received = new List<long>();
        var degradations = new List<DegradationOccurred>();
        await using var notifier = new EventNotifier(d => { lock (degradations) degradations.Add(d); });
        using var subscription = notifier.Subscribe(h => { lock (received) received.Add(h); });

        notifier.NotifyAppended(1);
        await notifier.DisposeAsync();

        lock (received)
            received.Should().Equal(1);
        // The subscriber list starts EMPTY: a clean delivery reports no degradation. (A phantom/null entry in
        // the initial list would throw on invoke and surface a spurious degradation — this guards that.)
        lock (degradations)
            degradations.Should().BeEmpty();
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Property_hostile_subscribers_never_affect_durability()
    {
        // Invariant (ADR-0015): for ANY append count, with a throwing subscriber attached, every append
        // succeeds and the log is complete — notification hostility cannot touch durability.
        var gen = Gen.Int[0, 60];

        gen.Sample(n =>
        {
            var notifier = new EventNotifier();
            try
            {
                using var subscription = notifier.Subscribe(_ => throw new InvalidOperationException("hostile"));
                var log = new InMemoryEventLog(new ManualClock(Origin), new MonotonicIdGenerator(), notifier);

                for (var i = 0; i < n; i++)
                    log.Append(Data(i));

                return log.LastSequence == n && log.ReadFrom(0).Count == n;
            }
            finally
            {
                notifier.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    /// <summary>A synchronous recording IEventNotifier for asserting exactly which heads write paths signal.</summary>
    private sealed class RecordingNotifier : IEventNotifier
    {
        public List<long> Heads { get; } = [];

        public void NotifyAppended(long headSequence)
        {
            lock (Heads)
                Heads.Add(headSequence);
        }

        public IDisposable Subscribe(Action<long> onAdvanced) => Fakes.NoopDisposable.Instance;
    }
}
