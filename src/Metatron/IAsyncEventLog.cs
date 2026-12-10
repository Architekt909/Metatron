namespace Metatron;

/// <summary>
/// The <b>async, streaming</b> read port (Metatron ADR-0058) — the asynchronous twin of <see cref="IEventLog"/>'s
/// forward and per-stream reads, for folding large logs without blocking. Each method returns an
/// <see cref="IAsyncEnumerable{T}"/> that the caller drives with <c>await foreach</c>;
/// events arrive in ascending <see cref="EventEnvelope.Sequence"/> order, the same set the synchronous
/// <see cref="IEventLog"/> read would return as of the moment enumeration begins.
/// <para>
/// The implementation pages <b>internally and boundedly</b> (Metatron ADR-0060): peak memory is one page, not
/// O(N), so a cold fold over a million-event log stays flat. SQLite has no async I/O, so the streaming benefit is
/// bounded memory + cooperative cancellation + an awaitable shape that composes with async hosts — not parallel
/// I/O. Cancellation is honored at page boundaries. The synchronous <see cref="IEventLog"/> reads are unchanged
/// and remain the right choice for small, bounded reads and the deterministic replay paths.
/// </para>
/// </summary>
public interface IAsyncEventLog
{
    /// <summary>
    /// Asynchronously streams every event whose sequence is strictly greater than
    /// <paramref name="afterSequence"/>, in ascending order — the async, internally-paged twin of
    /// <see cref="IEventLog.ReadFrom(long)"/>. The set is fixed at the head observed when enumeration starts.
    /// </summary>
    IAsyncEnumerable<EventEnvelope> ReadFromAsync(long afterSequence = 0, CancellationToken cancellationToken = default);

    /// <summary>
    /// Asynchronously streams every event in stream <paramref name="streamId"/> whose sequence is strictly
    /// greater than <paramref name="afterSequence"/>, in ascending order — the async, internally-paged twin of
    /// <see cref="IEventLog.ReadStream(string, long)"/>. <paramref name="streamId"/> is matched exactly (ordinal)
    /// and is opaque to Metatron.
    /// </summary>
    /// <exception cref="System.ArgumentNullException"><paramref name="streamId"/> is null.</exception>
    IAsyncEnumerable<EventEnvelope> ReadStreamAsync(string streamId, long afterSequence = 0, CancellationToken cancellationToken = default);

    /// <summary>
    /// Asynchronously streams every event carrying correlation id <paramref name="correlationId"/>, in ascending
    /// order — the async, internally-paged twin of <see cref="IEventLog.ReadByCorrelation(string)"/> (Metatron
    /// ADR-0057). A correlation can span many events, so this is the bounded-memory path: it pages internally
    /// (one page peak, ADR-0060) rather than materializing the whole set. <paramref name="correlationId"/> is
    /// matched exactly (ordinal) and is opaque to Metatron; the set is fixed at the head observed when
    /// enumeration starts. There is no async twin of <see cref="IEventLog.ReadById(string)"/> — a single-row
    /// point lookup has nothing to stream.
    /// </summary>
    /// <exception cref="System.ArgumentNullException"><paramref name="correlationId"/> is null.</exception>
    IAsyncEnumerable<EventEnvelope> ReadByCorrelationAsync(string correlationId, CancellationToken cancellationToken = default);
}
