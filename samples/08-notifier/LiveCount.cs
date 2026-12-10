using Metatron.Projections;

namespace Metatron.Samples.Notifier;

// A trivial projection: how many events have been folded. We keep it current via the notifier+pump, so its
// Position is the proof that "the log advanced" signal was delivered and acted upon.
internal sealed class LiveCount : IProjection
{
    public string Name => "demo.live-count";

    public long Position { get; private set; }

    public void Reset() => Position = 0;

    public void Apply(EventEnvelope @event) => Position = @event.Sequence;
}
