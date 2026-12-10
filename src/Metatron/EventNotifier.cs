using System.Diagnostics.CodeAnalysis;
using Metatron.Diagnostics;

namespace Metatron;

/// <summary>
/// The shipped <see cref="IEventNotifier"/> (Metatron ADR-0015): coalescing and hostile-proof.
/// <see cref="NotifyAppended"/> only raises a monotonic watermark and wakes one background drainer, so
/// it never blocks and never throws no matter what subscribers do; the drainer delivers the latest head
/// to subscribers (intermediate values are subsumed — subscribers read from their own cursor anyway, so
/// nothing is missed). A throwing subscriber is reported as a <see cref="DegradationOccurred"/> and
/// delivery continues — same degrade-don't-crash discipline as <see cref="ChannelEventSink"/>.
/// </summary>
/// <remarks>
/// One drainer delivers to subscribers sequentially: a subscriber that blocks forever stalls
/// notification delivery (never appends — those are untouched). Heads below an already-delivered head
/// are ignored (post-gate notification can reorder under concurrency; the watermark never regresses).
/// </remarks>
public sealed class EventNotifier : IEventNotifier, IAsyncDisposable
{
    // How often Quiesce re-checks its exit condition while it waits. The drainer pulses _passComplete after every
    // pass, so this interval matters only when a pulse lands before Quiesce begins to wait: the re-check then
    // finds the finished pass instead of waiting for a pulse that already happened.
    private static readonly TimeSpan MissedPulseRecheckInterval = TimeSpan.FromMilliseconds(50);

    private readonly Lock _subscribersGate = new();
    private readonly List<Subscription> _subscribers = [];
    private readonly Action<DegradationOccurred>? _onDegradation;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly Task _drain;
    // Pulsed by the drainer at the end of every wake cycle (after any delivery completes), so Quiesce can
    // wait for in-flight callbacks to finish without busy-spinning.
    private readonly ManualResetEventSlim _passComplete = new(initialState: false);
    // The async twin of _passComplete: completed, then replaced, by the drainer at the end of every pass and when it
    // exits, so QuiesceAsync can await the next pass without holding a thread. Continuations run asynchronously so the
    // drainer never runs a waiter's code inline.
    private TaskCompletionSource _nextPass = NewPassSignal();
    private long _announced;  // highest head ever notified (Interlocked max)
    private long _delivered;  // last head handed to subscribers (drainer-only)
    private volatile bool _delivering; // true while the drainer is inside subscriber callbacks (Quiesce reads it)
    private volatile bool _completed;  // disposal has begun: the drainer exits once everything announced is delivered
    private volatile bool _drained;    // the drainer has exited: no callback runs from here on

    /// <summary>
    /// Creates a notifier, reporting throwing subscribers to <paramref name="onDegradation"/>. An exception
    /// thrown by <paramref name="onDegradation"/> itself is ignored: the callback is the only place such a
    /// failure could be reported, and it must stop neither the drainer nor delivery to the other subscribers.
    /// </summary>
    public EventNotifier(Action<DegradationOccurred>? onDegradation = null)
    {
        _onDegradation = onDegradation;
        _drain = Task.Run(DrainAsync);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// This implementation delivers from a single background drainer thread and coalesces to the latest head
    /// (intermediate values are subsumed); a throwing subscriber is reported as a
    /// <see cref="DegradationOccurred"/> and never robs the others or the append path — see the type remarks.
    /// Disposing the returned subscription waits for its callback if that callback is running on another thread,
    /// so once disposal returns the callback is neither running nor called again. Because of that wait, never
    /// dispose a subscription while holding a lock its callback takes. A callback may dispose its own
    /// subscription; that disposal returns at once, and the callback is not called again.
    /// </remarks>
    public IDisposable Subscribe(Action<long> onAdvanced)
    {
        ArgumentNullException.ThrowIfNull(onAdvanced);
        var subscription = new Subscription(this, onAdvanced);
        lock (_subscribersGate)
            _subscribers.Add(subscription);
        return subscription;
    }

    /// <inheritdoc/>
    public void NotifyAppended(long headSequence)
    {
        // Raise the watermark to max(current, head) — a CAS loop, no locks, so the append path is never
        // blocked here regardless of subscriber behavior.
        var current = Interlocked.Read(ref _announced);
        while (headSequence > current)
        {
            var seen = Interlocked.CompareExchange(ref _announced, headSequence, current);
            if (seen == current)
                break;
            current = seen;
        }

        try
        {
            _wake.Release();
        }
        catch (ObjectDisposedException)
        {
            // Notified after disposal: the contract is never-throw; a late advisory signal is simply lost.
        }
    }

    private async Task DrainAsync()
    {
        try
        {
            while (true)
            {
                await _wake.WaitAsync().ConfigureAwait(false);

                var head = Interlocked.Read(ref _announced);
                if (head > _delivered)
                    DeliverPass(head);

                // Pulse Quiesce waiters after the delivery completes: at this point everything announced up to
                // `head` has been handed to every subscriber and no callback is in flight.
                SignalPassComplete();

                // Exit only once disposal began and everything announced has been delivered.
                if (_completed && Interlocked.Read(ref _announced) <= _delivered)
                    return;
            }
        }
        finally
        {
            // Whatever ends the loop, no callback runs after this point. Raising _drained before the final pulse
            // means a Quiesce woken by that pulse sees it, so a stopped drainer can never strand a waiter.
            _drained = true;
            SignalPassComplete();
        }
    }

    // One delivery pass: hands `head` to every current subscriber, in subscription order.
    private void DeliverPass(long head)
    {
        // _delivering brackets the callbacks so Quiesce knows a delivery is in flight even after _delivered has
        // been advanced. It is lowered only once every subscriber has returned, in a finally, so that no failure
        // can leave it raised and strand Quiesce.
        _delivering = true;
        try
        {
            // Release-write: Quiesce acquire-reads _delivered on another thread, so the advance is published with
            // matching release semantics to be seen promptly on every memory model. Because it follows the write of
            // _delivering above, a Quiesce that sees the new _delivered also sees _delivering = true.
            Volatile.Write(ref _delivered, head);
            foreach (var subscription in CopySubscribers())
                subscription.Deliver(head);
        }
        finally
        {
            _delivering = false;
        }
    }

    [SuppressMessage("Design", "CA1031",
        Justification = "A subscriber must degrade, not crash, the notifier on any failure (ADR-0002 sink discipline, applied to notification per ADR-0015).")]
    private void InvokeGuarded(Action<long> callback, long head)
    {
        try
        {
            callback(head);
        }
        catch (Exception ex)
        {
            ReportDegradation(ex.Message);
        }
    }

    [SuppressMessage("Design", "CA1031",
        Justification = "The degradation callback is the consumer's only observability hook, so its own failure has "
            + "nowhere else to report and must stop neither the drainer nor delivery to the other subscribers "
            + "(ADR-0002 sink discipline, applied to the hook itself).")]
    [SuppressMessage("Roslynator", "RCS1075:Avoid empty catch clause that catches System.Exception",
        Justification = "Swallowing is the point here; see the CA1031 justification.")]
    private void ReportDegradation(string reason)
    {
        if (_onDegradation is null)
            return;

        try
        {
            _onDegradation(new DegradationOccurred(nameof(EventNotifier), reason));
        }
        catch (Exception)
        {
            // Ignored on purpose; see the attribute.
        }
    }

    /// <summary>
    /// Blocks until every head announced before this call has been delivered to all subscribers and no
    /// subscriber callback is currently in flight, without disposing the notifier (it keeps accepting new
    /// notifications afterward). This is the teardown-ordering primitive (Metatron ADR-0049): a host disposing
    /// a resource its subscribers read (e.g. an event store a notifier callback folds) calls
    /// <see cref="Quiesce"/> before closing that resource, so an in-flight callback can never touch it after it
    /// is gone. Once disposal has completed it returns immediately (no further deliveries will occur); while a
    /// disposal is still delivering its final pass, it waits for that pass like any other.
    /// </summary>
    /// <remarks>
    /// Quiesce drains only what was announced before the call — it is not a barrier against notifications that
    /// arrive concurrently. Callers pair it with stopping the source of new notifications first (the store sets
    /// its closing flag, barring new appends, before quiescing); then no new head can be announced and the
    /// drain is final. A subscriber that blocks forever stalls the drainer, so Quiesce would wait for it — the
    /// same documented liveness contract as the drainer itself.
    /// </remarks>
    public void Quiesce()
    {
        // Every head announced up to here must be delivered before we return.
        var target = Interlocked.Read(ref _announced);
        while (true)
        {
            // Re-checked after each pulse to defeat the race where a delivery pass started before our target was
            // announced.
            if (IsQuiescedAt(target))
                return;

            // Wait for the drainer to finish a pass, then reset and re-check. The bounded wait keeps this robust
            // against a pulse set before we began waiting: we simply re-evaluate the condition.
            try
            {
                _passComplete.Wait(MissedPulseRecheckInterval);
                _passComplete.Reset();
            }
            catch (ObjectDisposedException)
            {
                // Disposal disposes the pulse only after the drainer has exited, so nothing more can be delivered.
                return;
            }
        }
    }

    /// <summary>
    /// The asynchronous form of <see cref="Quiesce"/>: completes once every head announced before this call has been
    /// delivered to all subscribers and no subscriber callback is in flight, without holding a thread while it waits.
    /// Same contract and teardown role as <see cref="Quiesce"/> (ADR-0049); an async host awaits this instead of
    /// parking a pool thread while a slow subscriber finishes.
    /// </summary>
    /// <param name="cancellationToken">Stops the wait. Cancelling does not cancel any delivery.</param>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled first.</exception>
    public async Task QuiesceAsync(CancellationToken cancellationToken = default)
    {
        var target = Interlocked.Read(ref _announced);
        while (true)
        {
            // Take the next-pass signal before the check: a pass that ends after the check completes this task, so
            // the await below cannot miss it. A pass that ended before the check is seen by the check itself.
            var nextPass = Volatile.Read(ref _nextPass).Task;
            if (IsQuiescedAt(target))
                return;

            await nextPass.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // Done when the drainer has exited (no more deliveries), or everything up to `target` has been delivered and no
    // callback is mid-flight. The test is _drained, not _completed: disposal raises _completed before the drainer runs
    // its final pass. _delivered is read before _delivering: the drainer sets _delivering, then advances _delivered,
    // and lowers _delivering only after every callback returns, so an acquire-read of an advanced _delivered also sees
    // _delivering = true and an in-flight pass is never mistaken for a finished one.
    private bool IsQuiescedAt(long target) =>
        _drained || (Interlocked.Read(ref _delivered) >= target && !_delivering);

    // Wakes both kinds of waiter at the end of a pass: the sync Quiesce through the event, the async one by completing
    // the current signal after swapping in a fresh one for the next pass.
    private void SignalPassComplete()
    {
        _passComplete.Set();
        Interlocked.Exchange(ref _nextPass, NewPassSignal()).TrySetResult();
    }

    private static TaskCompletionSource NewPassSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Subscription[] CopySubscribers()
    {
        lock (_subscribersGate)
            return [.. _subscribers];
    }

    /// <summary>Delivers any pending head, stops the drainer, and releases its resources.</summary>
    public async ValueTask DisposeAsync()
    {
        _completed = true;
        try
        {
            _wake.Release();
        }
        catch (ObjectDisposedException)
        {
            // Double dispose — the drainer is already gone.
        }

        await _drain.ConfigureAwait(false);
        _wake.Dispose();
        _passComplete.Dispose();
    }

    // One registration. The drainer copies the subscriber list and then calls each entry, so removing an entry
    // from the list cannot by itself stop a pass that already holds the copy. The callback therefore runs under
    // this subscription's own gate, and Dispose takes that gate to set the disposed flag: it waits for a callback
    // in flight on the drainer, and every later pass sees the flag and skips the callback. Lock is reentrant, so a
    // callback that disposes its own subscription on the drainer thread does not wait for itself.
    private sealed class Subscription(EventNotifier owner, Action<long> callback) : IDisposable
    {
        private readonly Lock _callbackGate = new();
        private bool _disposed;

        public void Deliver(long head)
        {
            lock (_callbackGate)
            {
                if (!_disposed)
                    owner.InvokeGuarded(callback, head);
            }
        }

        public void Dispose()
        {
            lock (owner._subscribersGate)
                owner._subscribers.Remove(this);
            lock (_callbackGate)
                _disposed = true;
        }
    }
}
