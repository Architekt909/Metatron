using Metatron.Diagnostics;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The shipped <see cref="EventNotifier"/> under hostile callers (ADR-0015, ADR-0049): a degradation callback
/// that throws must not kill the drainer or strand <see cref="EventNotifier.Quiesce"/> (and with it the
/// store's disposal); a disposed subscription is never called afterwards; and a <see cref="EventNotifier.Quiesce"/>
/// that races disposal still waits for the callback in flight. Every wait is bounded, so a regression fails the
/// test instead of hanging the suite.
/// </summary>
public sealed class EventNotifierDegradationTests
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
    public async Task A_throwing_degradation_callback_does_not_hang_disposal()
    {
        // The store names the trigger itself: a subscriber that reads a closing store throws, and the notifier
        // reports that through the degradation callback. A logging callback that throws in turn must not kill the
        // drainer, or Quiesce loops forever and the store's Dispose never returns.
        var notifier = new EventNotifier(_ => throw new InvalidOperationException("the logging sink is down"));
        var lastHealthyHead = 0L;
        // Not a using: on a regression the store's Dispose hangs, and a using would run it on this thread with no
        // bound. Every disposal below runs under the ceiling instead.
        var store = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator(), notifier: notifier);
        try
        {
            using var hostile = notifier.Subscribe(_ => throw new ObjectDisposedException("a closing store"));
            using var healthy = notifier.Subscribe(head => Interlocked.Exchange(ref lastHealthyHead, head));

            store.Store.Append(Data(1));
            await Task.Run(notifier.Quiesce).WaitAsync(Waits.HangCeiling);

            // The drainer survived the throwing callback: a later head still reaches the well-behaved subscriber.
            store.Store.Append(Data(2));
            await Task.Run(notifier.Quiesce).WaitAsync(Waits.HangCeiling);
            Interlocked.Read(ref lastHealthyHead).Should().Be(2, "a throwing degradation callback must not rob the other subscribers");
        }
        finally
        {
            // The store's disposal quiesces the notifier; it must return, not loop on a dead drainer.
            await Task.Run(store.Dispose).WaitAsync(Waits.HangCeiling);
        }

        // Disposing the notifier neither hangs nor rethrows the callback's exception.
        await notifier.DisposeAsync().AsTask().WaitAsync(Waits.HangCeiling);
    }

    [Fact]
    public async Task No_subscriber_is_called_after_disposal_completes()
    {
        // The drainer works from a copy of the subscriber list. A subscription disposed after that copy was taken
        // (here: while an earlier subscriber's callback is still running) must not be called once its Dispose has
        // returned, as IEventNotifier.Subscribe promises.
        await using var notifier = new EventNotifier();
        using var firstEntered = new ManualResetEventSlim(false);
        using var releaseFirst = new ManualResetEventSlim(false);
        using var first = notifier.Subscribe(_ =>
        {
            firstEntered.Set();
            releaseFirst.Wait(Waits.HangCeiling);
        });

        var disposeReturned = 0;
        var callsAfterDispose = 0;
        var second = notifier.Subscribe(_ =>
        {
            if (Volatile.Read(ref disposeReturned) == 1)
                Interlocked.Increment(ref callsAfterDispose);
        });

        notifier.NotifyAppended(1);
        firstEntered.Wait(Waits.HangCeiling).Should().BeTrue("the drainer must reach the first subscriber");

        // The pass that is running already holds the second subscriber in its copy of the list.
        second.Dispose();
        Volatile.Write(ref disposeReturned, 1);

        releaseFirst.Set();
        await Task.Run(notifier.Quiesce).WaitAsync(Waits.HangCeiling);

        Volatile.Read(ref callsAfterDispose).Should().Be(0, "no callback may be delivered after its subscription's disposal completes");
    }

    [Fact]
    public async Task Disposing_a_subscription_waits_for_its_callback_in_flight()
    {
        // The other half of the same promise: a Dispose that races that subscriber's own running callback returns
        // only once the callback has finished, so the caller can release what the callback reads.
        await using var notifier = new EventNotifier();
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var subscription = notifier.Subscribe(_ =>
        {
            entered.Set();
            release.Wait(Waits.HangCeiling);
        });

        notifier.NotifyAppended(1);
        entered.Wait(Waits.HangCeiling).Should().BeTrue("the drainer must reach the subscriber");

        var disposing = Task.Run(subscription.Dispose);
        (await Task.WhenAny(disposing, Task.Delay(Waits.BlockedProbe))).Should().NotBeSameAs(disposing,
            "disposal must not complete while the subscriber's callback is still running");

        release.Set();
        await disposing.WaitAsync(Waits.HangCeiling);
    }

    [Fact]
    public async Task A_subscriber_can_dispose_its_own_subscription_from_its_callback()
    {
        // Unsubscribing from inside the callback runs on the drainer thread, inside that very callback. It must
        // neither deadlock (the wait for an in-flight callback cannot wait for itself) nor be called again.
        await using var notifier = new EventNotifier();
        var calls = 0;
        IDisposable? subscription = null;
        using var subscribed = new ManualResetEventSlim(false);
        subscription = notifier.Subscribe(_ =>
        {
            subscribed.Wait(Waits.HangCeiling);
            Interlocked.Increment(ref calls);
            subscription!.Dispose();
        });
        subscribed.Set();

        notifier.NotifyAppended(1);
        await Task.Run(notifier.Quiesce).WaitAsync(Waits.HangCeiling);
        notifier.NotifyAppended(2);
        await Task.Run(notifier.Quiesce).WaitAsync(Waits.HangCeiling);

        Volatile.Read(ref calls).Should().Be(1, "a subscription disposed from its own callback is not called again");
    }

    [Fact]
    public async Task Quiesce_during_disposal_waits_for_the_callback_in_flight()
    {
        // Quiesce is the teardown primitive: a host calls it before closing what its subscribers read. When it
        // races DisposeAsync, the disposal flag is already up while the drainer is still inside a callback, so
        // Quiesce must keep waiting for that callback rather than return on the flag.
        var notifier = new EventNotifier();
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var subscription = notifier.Subscribe(_ =>
        {
            entered.Set();
            release.Wait(Waits.HangCeiling);
        });

        notifier.NotifyAppended(1);
        entered.Wait(Waits.HangCeiling).Should().BeTrue("the drainer must reach the subscriber");

        var disposing = notifier.DisposeAsync().AsTask();
        var quiescing = Task.Run(notifier.Quiesce);
        (await Task.WhenAny(quiescing, Task.Delay(Waits.BlockedProbe))).Should().NotBeSameAs(quiescing,
            "Quiesce must not return while a callback is still in flight, even once disposal has begun");

        release.Set();
        await quiescing.WaitAsync(Waits.HangCeiling);
        await disposing.WaitAsync(Waits.HangCeiling);

        // After disposal completes, Quiesce returns at once: nothing more will be delivered.
        await Task.Run(notifier.Quiesce).WaitAsync(Waits.HangCeiling);
    }

    [Fact]
    public async Task A_throwing_degradation_callback_is_still_called_for_each_failure()
    {
        // Guarding the callback must not silence it: every subscriber failure is still reported, even after the
        // callback itself threw for an earlier one.
        var reports = 0;
        await using var notifier = new EventNotifier(_ =>
        {
            Interlocked.Increment(ref reports);
            throw new InvalidOperationException("the logging sink is down");
        });
        using var hostile = notifier.Subscribe(_ => throw new InvalidOperationException("subscriber failure"));

        notifier.NotifyAppended(1);
        await Task.Run(notifier.Quiesce).WaitAsync(Waits.HangCeiling);
        notifier.NotifyAppended(2);
        await Task.Run(notifier.Quiesce).WaitAsync(Waits.HangCeiling);

        Volatile.Read(ref reports).Should().Be(2);
    }

    [Fact]
    public async Task A_degradation_report_names_the_notifier_and_the_subscriber_failure()
    {
        DegradationOccurred? report = null;
        await using var notifier = new EventNotifier(d => Volatile.Write(ref report, d));
        using var hostile = notifier.Subscribe(_ => throw new InvalidOperationException("subscriber failure"));

        notifier.NotifyAppended(1);
        await Task.Run(notifier.Quiesce).WaitAsync(Waits.HangCeiling);

        var seen = Volatile.Read(ref report);
        seen.Should().NotBeNull();
        seen!.Component.Should().Be(nameof(EventNotifier));
        seen.Reason.Should().Be("subscriber failure");
    }
}
