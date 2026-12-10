namespace Metatron;

/// <summary>
/// A synchronous, serializing decorator over an inner <see cref="IEventWriter"/>: it holds one private
/// <see cref="Lock"/> for the whole of each <see cref="Append(EventData)"/>, so concurrent callers can safely share a
/// single, <b>not-thread-safe</b> writer. It is one of Metatron's four writer modes: the synchronous
/// <see cref="IEventWriter"/>, this serializing decorator, the fire-and-forget <see cref="IEventSink"/>, and the
/// awaitable <see cref="IAsyncEventWriter"/>. It serves the consumer that has concurrent
/// writers over a writer implementation of its own that is not thread-safe, yet still needs an append
/// failure surfaced <b>now</b>: an exception from the inner writer <b>propagates</b> to the caller; it is
/// never swallowed the way <see cref="ChannelEventSink"/> degrades (ADR-0006). Note that
/// <c>Metatron.Sqlite.SqliteEventStore</c> serializes its own appends (ADR-0012) and does not need
/// this wrapper — the decorator remains for any other single-writer <see cref="IEventWriter"/>.
/// </summary>
/// <remarks>
/// <para><b>Scope — one writer resource.</b> This serializes exactly ONE writer resource. A consumer that
/// must atomically guard the event store <b>plus a sidecar</b> (e.g. appending to the log and
/// updating a correlation metadata table inside one critical section, via its own combined lock) must
/// keep that combined lock — wrapping only the store here would leave the sidecar update outside the critical
/// section. The decorator covers the common single-resource case; it does <b>not</b> make a multi-resource
/// transaction atomic, so such a consumer keeps its own combined lock and is not retrofitted.</para>
/// <para>Not reentrant: an inner writer that calls back into the same instance from the locked thread would
/// deadlock. Appends are serialized, not parallelized — throughput is that of the inner writer.</para>
/// </remarks>
public sealed class SynchronizedEventWriter : IEventWriter
{
    // System.Threading.Lock per the house convention (see InMemoryEventLog) — a dedicated lock object, never a
    // bare `object`, so the `lock` statement binds to Lock.EnterScope rather than Monitor.
    private readonly Lock _gate = new();
    private readonly IEventWriter _inner;
    private readonly IEventNotifier? _notifier;

    /// <summary>
    /// Creates a writer that serializes every append to <paramref name="inner"/>. When a
    /// <paramref name="notifier"/> is supplied, it is signalled after each successful append (ADR-0015) —
    /// don't also wire one into the inner writer, or every append notifies twice (harmless under the
    /// monotonic-watermark semantics, but pointless).
    /// </summary>
    /// <param name="inner">The underlying writer whose appends must be serialized. Must not be null.</param>
    /// <param name="notifier">Optional in-process append notification target (ADR-0015).</param>
    /// <exception cref="ArgumentNullException"><paramref name="inner"/> is null.</exception>
    public SynchronizedEventWriter(IEventWriter inner, IEventNotifier? notifier = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _notifier = notifier;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Holds the lock for the entire inner append, so the next caller cannot enter until this one has fully
    /// returned (or thrown). The inner writer's stamped envelope and any exception both flow straight back to
    /// the caller — this decorator adds serialization only, never altering the may-throw contract.
    /// </remarks>
    public EventEnvelope Append(EventData data)
    {
        EventEnvelope envelope;
        lock (_gate)
            envelope = _inner.Append(data);

        // Notify after releasing the lock (ADR-0015): dispatch never extends the serialized section.
        _notifier?.NotifyAppended(envelope.Sequence);
        return envelope;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Forwarded under the same lock as the plain append, so an expected-version check against a
    /// not-thread-safe inner is serialized with every other append through this decorator. A
    /// <see cref="ConcurrencyException"/> from the inner writer propagates like any other failure
    /// (and nothing is notified — only successful appends advance the head).
    /// </remarks>
    public EventEnvelope Append(EventData data, long expectedStreamVersion)
    {
        EventEnvelope envelope;
        lock (_gate)
            envelope = _inner.Append(data, expectedStreamVersion);

        _notifier?.NotifyAppended(envelope.Sequence);
        return envelope;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The whole batch commits under one hold of this decorator's lock, so the inner writer's atomic
    /// batch (ADR-0056) is also serialized against every other append through this decorator. One head
    /// notification fires after the lock, for the batch's last event — matching the inner store's own
    /// single-notify-per-batch (don't wire a notifier into both, or each batch notifies twice). An empty
    /// batch notifies nothing.
    /// </remarks>
    public IReadOnlyList<EventEnvelope> Append(IReadOnlyList<EventData> batch)
    {
        IReadOnlyList<EventEnvelope> envelopes;
        lock (_gate)
            envelopes = _inner.Append(batch);

        if (envelopes.Count > 0)
            _notifier?.NotifyAppended(envelopes[^1].Sequence);
        return envelopes;
    }
}
