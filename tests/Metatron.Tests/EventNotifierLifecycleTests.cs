using System.Runtime.CompilerServices;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Two lifecycle guarantees of the shipped <see cref="EventNotifier"/> (Metatron ADR-0015 / ADR-0049) that no delivery
/// test can see: disposing a subscription lets its callback (and everything the callback captures) be collected, and
/// <see cref="EventNotifier.DisposeAsync"/> never needs the caller's synchronization context to finish, so a host that
/// blocks on it from a UI thread does not deadlock.
/// </summary>
public sealed class EventNotifierLifecycleTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task A_disposed_subscription_no_longer_keeps_its_callback_alive()
    {
        // Subscribe/unsubscribe churn (a view opened and closed per request) must not accumulate registrations: once
        // disposed, the notifier holds no reference to the subscriber's callback or its captured state.
        await using var notifier = new EventNotifier();

        var captured = SubscribeThenDispose(notifier);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        captured.IsAlive.Should().BeFalse("a disposed subscription must be removed from the notifier, not merely muted");
    }

    [Fact]
    public async Task DisposeAsync_completes_for_a_caller_whose_synchronization_context_never_pumps()
    {
        using var callbackEntered = new ManualResetEventSlim();
        using var releaseCallback = new ManualResetEventSlim();
        var notifier = new EventNotifier();
        using var subscription = notifier.Subscribe(_ =>
        {
            callbackEntered.Set();
            releaseCallback.Wait(Patience);
        });
        notifier.NotifyAppended(1);
        callbackEntered.Wait(Patience).Should().BeTrue("precondition: a delivery is in flight, so disposal must wait for it");

        // Start disposal on a "UI thread" blocked in sync-over-async: the disposal's wait for the in-flight delivery
        // must not resume on that thread, or it never resumes at all.
        var context = new NonPumpingSynchronizationContext();
        var disposal = context.RunInside(() => notifier.DisposeAsync().AsTask());
        releaseCallback.Set();

        var finished = await Task.WhenAny(disposal, Task.Delay(Patience));
        finished.Should().BeSameAs(disposal, "DisposeAsync must not post its continuation to the caller's context");
        context.Posted.Should().Be(0);
    }

    [Fact]
    public async Task QuiesceAsync_waits_for_an_in_flight_callback_without_blocking_the_caller()
    {
        using var callbackEntered = new ManualResetEventSlim();
        using var releaseCallback = new ManualResetEventSlim();
        await using var notifier = new EventNotifier();
        using var subscription = notifier.Subscribe(_ =>
        {
            callbackEntered.Set();
            releaseCallback.Wait(Patience);
        });
        notifier.NotifyAppended(1);
        callbackEntered.Wait(Patience).Should().BeTrue("precondition: a delivery is in flight");

        // Called on this thread: an implementation that blocked would not return until the callback was released.
        var quiesced = notifier.QuiesceAsync();
        quiesced.IsCompleted.Should().BeFalse("the callback is still running, so the drain is not finished");

        releaseCallback.Set();
        var finished = await Task.WhenAny(quiesced, Task.Delay(Patience));
        finished.Should().BeSameAs(quiesced, "the drain completes once the in-flight callback returns");
    }

    [Fact]
    public async Task QuiesceAsync_completes_at_once_after_disposal_and_honours_cancellation_while_waiting()
    {
        var disposed = new EventNotifier();
        await disposed.DisposeAsync();
        disposed.QuiesceAsync().IsCompleted.Should().BeTrue("no delivery can happen after disposal");

        using var releaseCallback = new ManualResetEventSlim();
        using var callbackEntered = new ManualResetEventSlim();
        await using var notifier = new EventNotifier();
        using var subscription = notifier.Subscribe(_ =>
        {
            callbackEntered.Set();
            releaseCallback.Wait(Patience);
        });
        notifier.NotifyAppended(1);
        callbackEntered.Wait(Patience).Should().BeTrue("precondition: a delivery is in flight");

        using var cancel = new CancellationTokenSource();
        var quiesced = notifier.QuiesceAsync(cancel.Token);
        await cancel.CancelAsync();

        await quiesced.Invoking(t => t).Should().ThrowAsync<OperationCanceledException>();
        releaseCallback.Set();
    }

    // Kept out of line so no local in the test method roots the callback's target.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference SubscribeThenDispose(EventNotifier notifier)
    {
        var view = new LiveView();
        notifier.Subscribe(view.OnAdvanced).Dispose();
        return new WeakReference(view);
    }

    private sealed class LiveView
    {
        public long Head { get; private set; }

        public void OnAdvanced(long head) => Head = head;
    }
}
