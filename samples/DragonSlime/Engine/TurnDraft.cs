using DragonSlime.Events;
using DragonSlime.Projection;
using Metatron;
using Metatron.Serialization;

namespace DragonSlime.Engine;

/*
  TurnDraft: one turn's events before they are written. State starts as a copy of the live state the draft is given,
  and Add folds each event into it. Events holds the same events in Add order, each carrying the cause the draft was
  given.
*/
internal sealed class TurnDraft
{
    private readonly List<EventData> _events = [];
    private readonly string _sessionId;
    private readonly string? _cause;

    internal TurnDraft(GameProjection live, string sessionId, string? cause)
    {
        State = live.Copy();
        _sessionId = sessionId;
        _cause = cause;
    }

    // The turn's working state: the copy, with every event added so far folded in.
    internal GameProjection State { get; }

    // The turn's events, in the order Add received them.
    internal IReadOnlyList<EventData> Events => _events;

    // Buffer one event, under the kind GamePayloads.Write gives its payload, and fold it into State.
    internal void Add(IEvent payload)
    {
        var (kind, json) = GamePayloads.Write(payload);
        var data = new EventData
        {
            StreamId = _sessionId,
            Kind = kind,
            Payload = json,
            SchemaVersion = GameEventKind.SchemaVersion,
            CorrelationId = _sessionId,
            CausationId = _cause,
        };
        _events.Add(data);

        // The envelope folded here, into the copy only, takes the copy's next position as its Sequence, an empty Id and
        // the default time.
        State.Apply(new EventEnvelope
        {
            Id = string.Empty,
            Sequence = State.Position + 1,
            OccurredAt = default,
            StreamId = data.StreamId,
            Kind = data.Kind,
            Payload = data.Payload,
            SchemaVersion = data.SchemaVersion,
            CorrelationId = data.CorrelationId,
            CausationId = data.CausationId,
        });
    }
}
