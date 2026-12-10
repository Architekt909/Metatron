using Metatron.Projections;

namespace Metatron.Samples.TimeTravel;

// The smallest possible projection: a running integer total. Each "counter.added.vN" event carries an
// amount that is summed. Tiny on purpose — time-travel is about which events are folded (1..N), so the fold
// itself stays trivial and the assertion is unambiguous.
internal sealed class Counter : IProjection
{
    public string Name => "demo.counter";

    public long Position { get; private set; }

    public long Total { get; private set; }

    public void Reset()
    {
        Total = 0;
        Position = 0;
    }

    public void Apply(EventEnvelope @event)
    {
        // The payload is "<integer>" — a deliberately minimal opaque body so the teaching point is the
        // replay bound, not JSON shape. long.Parse over invariant culture keeps it deterministic.
        Total += long.Parse(@event.Payload, System.Globalization.CultureInfo.InvariantCulture);
        Position = @event.Sequence;
    }
}
