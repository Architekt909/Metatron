using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;

namespace Metatron;

/// <summary>
/// The async, durable, throwing writer (Metatron ADR-0058), one of Metatron's four writer modes: the synchronous
/// <see cref="IEventWriter"/>, the serializing <see cref="SynchronizedEventWriter"/>, the fire-and-forget
/// <see cref="IEventSink"/>, and this awaitable <see cref="IAsyncEventWriter"/>.
/// <see cref="AppendAsync(EventData, CancellationToken)"/> enqueues to a <b>single background writer</b> and
/// returns a task that completes when the event is <b>durably written</b> and <b>faults</b> on failure —
/// genuine async, never <c>Task.Run</c> fakery. The blocking fsync runs on the one drain thread, so an async
/// host never blocks a thread-pool thread through it (no sync-over-async starvation), and — unlike the
/// best-effort <see cref="ChannelEventSink"/> — an append is <b>never silently dropped</b>: under backpressure
/// the enqueue awaits a free slot, and a failed durable write faults that append's task instead of degrading.
/// <para>
/// Determinism is intact: the single inner <see cref="IEventWriter"/> still assigns the globally monotonic
/// sequence in drain order, and the channel is single-reader first-in-first-out, so events enqueued in order get sequences in
/// that order — identical to calling the synchronous <see cref="IEventWriter"/> directly. Wraps any
/// <see cref="IEventWriter"/> (typically <c>Metatron.Sqlite.SqliteEventStore</c>); it does not own that writer
/// and will not dispose it.
/// </para>
/// </summary>
public sealed class DurableChannelWriter : IAsyncEventWriter, IAsyncDisposable
{
    /// <summary>
    /// The default bounded-queue capacity: the maximum number of un-drained appends buffered before
    /// <c>AppendAsync</c> starts <b>awaiting</b> a free slot (backpressure), rather than dropping. Sized like
    /// <see cref="ChannelEventSink.DefaultCapacity"/> so a transient durable-write stall is absorbed without
    /// blocking, while a runaway producer cannot exhaust memory.
    /// </summary>
    public const int DefaultCapacity = 65_536;

    private readonly IEventWriter _writer;
    private readonly IEventNotifier? _notifier;
    // The channel carries closures ("jobs"): each performs the inner append and completes its own
    // TaskCompletionSource. SingleReader: exactly one background drainer, so appends run one at a time in
    // first-in-first-out enqueue order — the property the ordering/determinism tests assert.
    private readonly Channel<Action> _channel;
    private readonly Task _drain;

    /// <summary>
    /// Creates an async writer that drains durably to <paramref name="writer"/>. When a <paramref name="notifier"/>
    /// is supplied it is signalled after each successful append (ADR-0015) — don't also wire one into
    /// <paramref name="writer"/>, or every append notifies twice. <paramref name="capacity"/> bounds the in-flight
    /// queue (default <see cref="DefaultCapacity"/>); once full, <c>AppendAsync</c> awaits a free slot instead of
    /// dropping (the durable contract) or growing without bound.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="writer"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capacity"/> is not positive.</exception>
    public DurableChannelWriter(IEventWriter writer, IEventNotifier? notifier = null, int capacity = DefaultCapacity)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _writer = writer;
        _notifier = notifier;
        _channel = Channel.CreateBounded<Action>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        _drain = Task.Run(DrainAsync);
    }

    /// <inheritdoc/>
    public Task<EventEnvelope> AppendAsync(EventData data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        return EnqueueAppend(() => _writer.Append(data), envelope => envelope.Sequence, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<EventEnvelope> AppendAsync(EventData data, long expectedStreamVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedStreamVersion);
        // A ConcurrencyException from the version check faults the caller's task like any other failure.
        return EnqueueAppend(() => _writer.Append(data, expectedStreamVersion), envelope => envelope.Sequence, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<EventEnvelope>> AppendAsync(IReadOnlyList<EventData> batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        // One head notification per batch, for its last event (ADR-0015); an empty batch notifies nothing.
        return EnqueueAppend(() => _writer.Append(batch), envelopes => envelopes.Count > 0 ? envelopes[^1].Sequence : null, cancellationToken);
    }

    // Builds the job every overload shares: run the inner append on the drain thread, notify the head it reached,
    // and complete the caller's task — or fault it, so one failed append never kills the drainer that serves the
    // rest. `headOf` names the sequence to notify (null notifies nothing).
    private Task<TResult> EnqueueAppend<TResult>(Func<TResult> append, Func<TResult, long?> headOf, CancellationToken cancellationToken)
    {
        // RunContinuationsAsynchronously is load-bearing: without it the awaiter's continuation would run inline
        // on the single drain thread when SetResult fires, stalling the one writer behind a slow caller. With it,
        // continuations hop to the thread pool and the drainer immediately moves to the next append.
        var completion = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        return EnqueueAsync(completion, () =>
        {
            try
            {
                var result = append();
                if (headOf(result) is { } head)
                    _notifier?.NotifyAppended(head);
                completion.SetResult(result);
            }
            catch (Exception ex)
            {
                completion.SetException(ex); // fault this append; the drainer survives to serve the rest
            }
        }, cancellationToken);
    }
    // Enqueues the job and returns the task that completes when the drainer runs it. The result type rides on the
    // caller's TaskCompletionSource, so single and batch share one enqueue routine.
    private async Task<TResult> EnqueueAsync<TResult>(TaskCompletionSource<TResult> completion, Action job, CancellationToken cancellationToken)
    {
        try
        {
            // WriteAsync applies async backpressure when the bounded queue is full — the durable contract waits
            // for a slot, it never drops (the opposite of ChannelEventSink.TryWrite). The token cancels only this
            // enqueue wait; an append already accepted for draining still runs to durable completion.
            await _channel.Writer.WriteAsync(job, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException oce)
        {
            completion.TrySetCanceled(oce.CancellationToken);
        }
        catch (ChannelClosedException)
        {
            // DisposeAsync completed the writer before this append was accepted: surface a typed, actionable error
            // (the event was NOT written) rather than leaking the raw channel-closed exception.
            completion.TrySetException(new ObjectDisposedException(nameof(DurableChannelWriter),
                "The async writer was disposed before this append was enqueued; the event was not written."));
        }

        return await completion.Task.ConfigureAwait(false);
    }

    [SuppressMessage("Design", "CA1031",
        Justification = "Each job completes its own TaskCompletionSource inside its try/catch; this outer guard only "
            + "stops a job delegate that threw before routing from killing the single drainer: a dead drainer "
            + "would silently strand every later append (ADR-0002 sink discipline, applied to the durable drainer).")]
    [SuppressMessage("Roslynator", "RCS1075:Avoid empty catch clause that catches System.Exception",
        Justification = "Swallowing is the point here; see the CA1031 justification.")]
    private async Task DrainAsync()
    {
        await foreach (var job in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                job();
            }
            catch (Exception)
            {
                // Unreachable in normal operation (jobs route their own result or fault); see the attributes.
            }
        }
    }

    /// <summary>
    /// Completes the queue and awaits the background writer, so every already-enqueued append finishes durably
    /// (or faults). Appends still blocked awaiting a slot fault with a typed <see cref="ObjectDisposedException"/>.
    /// The inner writer is not owned and not disposed. A second call is a no-op.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        // TryComplete, not Complete: a second dispose (an explicit call plus `await using`) finds the writer
        // already completed and must not throw.
        _channel.Writer.TryComplete();
        await _drain.ConfigureAwait(false);
    }
}
