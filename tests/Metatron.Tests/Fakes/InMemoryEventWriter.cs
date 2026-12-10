using System.Globalization;

namespace Metatron.Tests.Fakes;

/// <summary>An in-memory <see cref="IEventWriter"/> that records appends (for sink tests, no DB).</summary>
internal sealed class InMemoryEventWriter : IEventWriter
{
    private readonly Lock _gate = new();
    private readonly List<EventEnvelope> _events = [];
    private long _sequence;

    public IReadOnlyList<EventEnvelope> Events
    {
        get
        {
            lock (_gate)
                return [.. _events];
        }
    }

    public EventEnvelope Append(EventData data, long expectedStreamVersion)
    {
        lock (_gate)
        {
            // Mirrors the production semantics (ADR-0013 as amended by ADR-0033): version = the
            // sequence of the stream's LAST event (0 when it has none); mismatch throws and changes nothing.
            var actual = StreamHeadSequence(data.StreamId);
            if (actual != expectedStreamVersion)
                throw new ConcurrencyException(data.StreamId, expectedStreamVersion, actual);
        }

        return Append(data);
    }

    // The sequence of the stream's last event, or 0; caller holds _gate. _events is append-ordered.
    private long StreamHeadSequence(string streamId)
    {
        for (var i = _events.Count - 1; i >= 0; i--)
            if (string.Equals(_events[i].StreamId, streamId, StringComparison.Ordinal))
                return _events[i].Sequence;
        return 0;
    }

    // Batch is a simple loop over the single append (this fake needs no real atomicity — that contract is
    // exercised against SqliteEventStore / InMemoryEventLog). Not taken under one lock hold: Lock is non-reentrant.
    public IReadOnlyList<EventEnvelope> Append(IReadOnlyList<EventData> batch)
    {
        var envelopes = new EventEnvelope[batch.Count];
        for (var i = 0; i < batch.Count; i++)
            envelopes[i] = Append(batch[i]);
        return envelopes;
    }

    public EventEnvelope Append(EventData data)
    {
        lock (_gate)
        {
            _sequence++;
            var envelope = new EventEnvelope
            {
                Id = "evt-" + _sequence.ToString(CultureInfo.InvariantCulture),
                Sequence = _sequence,
                OccurredAt = default,
                StreamId = data.StreamId,
                Kind = data.Kind,
                Payload = data.Payload,
                SchemaVersion = data.SchemaVersion,
                CorrelationId = data.CorrelationId,
                CausationId = data.CausationId,
                Metadata = data.Metadata,
            };
            _events.Add(envelope);
            return envelope;
        }
    }
}
