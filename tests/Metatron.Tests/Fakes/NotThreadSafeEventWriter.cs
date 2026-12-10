using System.Globalization;

namespace Metatron.Tests.Fakes;

/// <summary>
/// A deliberately <b>not-thread-safe</b> <see cref="IEventWriter"/> that models the SqliteEventStore's
/// single-writer assumption: it sequences with a plain non-atomic read-modify-write and appends to a bare
/// <see cref="List{T}"/>, both of which corrupt under concurrent entry. It also flags any concurrent entry
/// (<see cref="ConcurrencyViolationDetected"/>) — so a test wrapping it in <c>SynchronizedEventWriter</c> can
/// assert the wrapper actually serialized callers, not merely that the output happened to come out intact.
/// </summary>
internal sealed class NotThreadSafeEventWriter : IEventWriter
{
    private readonly List<EventEnvelope> _events = [];
    private long _sequence;
    private int _callersInside;
    private volatile bool _violation;

    /// <summary>True if two callers were ever inside <see cref="Append"/> at once — i.e. the wrapper failed.</summary>
    public bool ConcurrencyViolationDetected => _violation;

    /// <summary>The recorded log. Only safe to read after all appends have completed.</summary>
    public IReadOnlyList<EventEnvelope> Events => _events;

    public EventEnvelope Append(EventData data, long expectedStreamVersion)
    {
        // Deliberately non-atomic like the rest of this fake: a wrapper that fails to serialize callers
        // lets the check and the append interleave (which is exactly what tests want to be able to catch).
        // Version = the sequence of the stream's last event (ADR-0033), mirroring the real store.
        long actual = 0;
        for (var i = _events.Count - 1; i >= 0; i--)
            if (string.Equals(_events[i].StreamId, data.StreamId, StringComparison.Ordinal))
            {
                actual = _events[i].Sequence;
                break;
            }
        if (actual != expectedStreamVersion)
            throw new ConcurrencyException(data.StreamId, expectedStreamVersion, actual);
        return Append(data);
    }

    // Deliberately non-atomic batch (a plain loop), matching the rest of this fake: a wrapper that fails to
    // serialize callers lets batch appends interleave too — exactly what concurrency tests want to catch.
    public IReadOnlyList<EventEnvelope> Append(IReadOnlyList<EventData> batch)
    {
        var envelopes = new EventEnvelope[batch.Count];
        for (var i = 0; i < batch.Count; i++)
            envelopes[i] = Append(batch[i]);
        return envelopes;
    }

    public EventEnvelope Append(EventData data)
    {
        // Interlocked is the ONLY synchronization here, and it exists purely to *detect* a serialization
        // failure — the actual append below stays deliberately unguarded.
        if (Interlocked.Increment(ref _callersInside) > 1)
            _violation = true;
        try
        {
            // Non-atomic sequencing, mirroring SqliteEventStore's last_insert_rowid: read, widen the
            // read-modify-write window, then write. Correct ONLY if the caller serializes us; an unguarded
            // race here would duplicate or skip sequence numbers.
            var next = _sequence + 1;
            Thread.Yield();
            _sequence = next;

            var envelope = new EventEnvelope
            {
                Id = "evt-" + next.ToString(CultureInfo.InvariantCulture),
                Sequence = next,
                OccurredAt = default,
                StreamId = data.StreamId,
                Kind = data.Kind,
                Payload = data.Payload,
                SchemaVersion = data.SchemaVersion,
                CorrelationId = data.CorrelationId,
                CausationId = data.CausationId,
                Metadata = data.Metadata,
            };
            _events.Add(envelope); // List<T>.Add is itself not thread-safe — another way concurrency would corrupt this.
            return envelope;
        }
        finally
        {
            Interlocked.Decrement(ref _callersInside);
        }
    }
}
