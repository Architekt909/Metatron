namespace Metatron;

/// <summary>
/// The <b>async, durable, throwing</b> write port (Metatron ADR-0058) — the fourth writer mode beside the
/// synchronous <see cref="IEventWriter"/>, the serializing <see cref="SynchronizedEventWriter"/>, and the
/// fire-and-forget <see cref="IEventSink"/>. Each <c>AppendAsync</c> returns a <see cref="Task"/>
/// that completes <b>only when the event is durably written</b> and <b>faults</b> (with the underlying
/// exception) on failure — so an async host (an MCP server, a web handler, an agent runtime) gets an awaitable
/// append that surfaces errors, without blocking a thread-pool thread through the fsync (sync-over-async
/// starvation) and without the silent-drop risk of <see cref="IEventSink"/>.
/// <para>
/// The canonical implementation, <see cref="DurableChannelWriter"/>, enqueues to a single background writer and
/// completes a per-append <see cref="TaskCompletionSource{TResult}"/> once the row is
/// durable; the blocking fsync runs on the one writer thread, not the caller's. Ordering and the globally
/// monotonic sequence are unchanged from the synchronous path — the single writer still assigns sequence in
/// drain order — so the replay oracle is unaffected.
/// </para>
/// </summary>
public interface IAsyncEventWriter
{
    /// <summary>
    /// Durably appends <paramref name="data"/> and completes with the stamped, sequenced envelope. The returned
    /// task faults if the append fails. <paramref name="cancellationToken"/> cancels only the wait to <b>enqueue</b>
    /// the append (under sustained backpressure); once the append is accepted for writing it runs to completion —
    /// a durable write cannot be un-done.
    /// </summary>
    Task<EventEnvelope> AppendAsync(EventData data, CancellationToken cancellationToken = default);

    /// <summary>
    /// Optimistic-concurrency async append (Metatron ADR-0013): the async twin of
    /// <see cref="IEventWriter.Append(EventData, long)"/>. Completes with the stamped envelope only if the stream
    /// is still at <paramref name="expectedStreamVersion"/>; otherwise the task faults with a
    /// <see cref="ConcurrencyException"/>. <paramref name="cancellationToken"/> cancels only the enqueue wait.
    /// </summary>
    Task<EventEnvelope> AppendAsync(EventData data, long expectedStreamVersion, CancellationToken cancellationToken = default);

    /// <summary>
    /// Durably appends <paramref name="batch"/> as ONE atomic unit (Metatron ADR-0056) — the async twin of
    /// <see cref="IEventWriter.Append(IReadOnlyList{EventData})"/>. Completes with the
    /// stamped envelopes in order; faults (and writes nothing) if any event fails. An empty batch completes with
    /// an empty list. <paramref name="cancellationToken"/> cancels only the enqueue wait.
    /// </summary>
    Task<IReadOnlyList<EventEnvelope>> AppendAsync(IReadOnlyList<EventData> batch, CancellationToken cancellationToken = default);
}
