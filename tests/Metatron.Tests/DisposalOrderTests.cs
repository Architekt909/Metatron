using Metatron;
using Metatron.Diagnostics;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Teardown ordering (ADR-0049). A notifier subscriber can read the store (the notifier plus pump "live view" is
/// the canonical composition), and it runs on the notifier's background drainer. If the store closed before the
/// caller-owned notifier drained, a late callback would read a disposed store: an
/// <see cref="ObjectDisposedException"/> the notifier reports as a degradation, silently stopping the live view.
/// The store quiesces the notifier before closing, so an in-flight callback finishes against a still-open store:
/// teardown is order-robust, and <see cref="EventNotifier.Quiesce"/> drains without disposing.
/// </summary>
public sealed class DisposalOrderTests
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
    public async Task Disposing_the_store_before_the_notifier_does_not_let_a_callback_read_a_disposed_store()
    {
        // The unsafe order on purpose: dispose the store while a subscriber that reads it is in flight on the
        // drainer. The callback is held at its entry, so the dispose provably starts while it is in flight. Without a
        // quiesce-before-close the dispose would finish while the callback is parked, and the callback's read after
        // release would throw ObjectDisposedException, which the notifier reports as a degradation (the live view
        // silently dies). The quiesce-before-close dispose waits for the callback, so its read sees an open store.
        var degradations = new List<DegradationOccurred>();
        var notifier = new EventNotifier(d => { lock (degradations) degradations.Add(d); });

        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator(), notifier: notifier);
        var store = temp.Store;

        using var callbackEntered = new ManualResetEventSlim();
        using var releaseCallback = new ManualResetEventSlim();
        var headReadInCallback = -1L;
        using var subscription = notifier.Subscribe(_ =>
        {
            callbackEntered.Set();
            releaseCallback.Wait(Waits.HangCeiling);
            Interlocked.Exchange(ref headReadInCallback, store.LastSequence); // throws if the store closed under us
        });

        // One append announces a head and wakes the drainer; wait until the callback is provably in flight.
        store.Append(Data(1));
        callbackEntered.Wait(Waits.HangCeiling).Should().BeTrue("precondition: the subscriber callback is in flight");

        // Dispose the store now, on its own thread, while the callback is parked: the unsafe order.
        var disposal = Task.Factory.StartNew(
            store.Dispose, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        (await Task.WhenAny(disposal, Task.Delay(Waits.BlockedProbe))).Should().NotBeSameAs(disposal,
            "the store must wait for the in-flight callback before it closes the connection");

        releaseCallback.Set();
        (await Task.WhenAny(disposal, Task.Delay(Waits.HangCeiling))).Should().BeSameAs(disposal,
            "the dispose completes once the callback returns");
        await disposal;

        // The callback's read ran against an open store: no ObjectDisposedException, no degradation.
        await notifier.DisposeAsync();
        lock (degradations)
        {
            degradations.Should().BeEmpty(
                "the store must drain the notifier before closing, so an in-flight callback never reads a disposed store");
        }

        Interlocked.Read(ref headReadInCallback).Should().Be(1, "the callback read the head of the still-open store");
    }

    [Fact]
    public async Task Quiesce_drains_pending_delivery_without_disposing_the_notifier()
    {
        // Quiesce is a drain, NOT a dispose: after it returns, the announced head has been delivered, and the
        // notifier still accepts and delivers further notifications.
        var received = new List<long>();
        await using var notifier = new EventNotifier();
        using var subscription = notifier.Subscribe(h => { lock (received) received.Add(h); });

        notifier.NotifyAppended(1);
        notifier.Quiesce();
        lock (received)
            received.Should().Contain(1, "Quiesce blocks until the announced head is delivered");

        // Still alive: a later notification is delivered normally.
        notifier.NotifyAppended(2);
        Waits.Until(() => { lock (received) return received.Contains(2); }, "head 2 delivered after Quiesce");
    }

    [Fact]
    public async Task Quiesce_on_an_idle_notifier_returns()
    {
        await using var notifier = new EventNotifier();
        // Nothing announced: Quiesce has nothing to wait for and must not block. It runs off the test thread under a
        // ceiling, so a Quiesce that blocked forever fails this test instead of hanging the run.
        await Task.Run(notifier.Quiesce).WaitAsync(Waits.HangCeiling);
    }

    [Fact]
    public void Disposing_the_store_with_a_custom_notifier_still_closes_cleanly()
    {
        // A custom IEventNotifier (not the shipped EventNotifier) has no drain hook; the store must still
        // dispose cleanly — it simply keeps the prior best-effort behavior for that notifier (its callbacks
        // own tolerating a closing store, per the IEventNotifier contract).
        var heads = new List<long>();
        var custom = new RecordingNotifier(heads);
        using (var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator(), notifier: custom))
        {
            temp.Store.Append(Data(1));
            temp.Store.Append(Data(2));
        }

        heads.Should().Equal(1, 2);
    }

    private sealed class RecordingNotifier(List<long> heads) : IEventNotifier
    {
        public void NotifyAppended(long headSequence)
        {
            lock (heads)
                heads.Add(headSequence);
        }

        public IDisposable Subscribe(Action<long> onAdvanced) => Fakes.NoopDisposable.Instance;
    }

    [Fact]
    public async Task DisposeAsync_awaits_an_in_flight_callback_instead_of_blocking_the_caller()
    {
        // An async host disposing the store while a slow subscriber runs must not park its thread on that subscriber.
        // Called on this thread: a DisposeAsync that drained the notifier synchronously would not return until the
        // callback was released, and the returned task would already be complete.
        var patience = TimeSpan.FromSeconds(10);
        using var callbackEntered = new ManualResetEventSlim();
        using var releaseCallback = new ManualResetEventSlim();
        await using var notifier = new EventNotifier();
        var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator(), notifier: notifier);
        using var subscription = notifier.Subscribe(_ =>
        {
            callbackEntered.Set();
            releaseCallback.Wait(patience);
        });
        temp.Store.Append(Data(1));
        callbackEntered.Wait(patience).Should().BeTrue("precondition: a delivery is in flight");

        var disposal = temp.Store.DisposeAsync().AsTask();
        disposal.IsCompleted.Should().BeFalse("the in-flight callback has not returned, so the drain is still pending");

        releaseCallback.Set();
        var finished = await Task.WhenAny(disposal, Task.Delay(patience));
        finished.Should().BeSameAs(disposal, "disposal completes once the callback returns");
        temp.Dispose(); // the store is already closed; this releases the temp file
    }
}
