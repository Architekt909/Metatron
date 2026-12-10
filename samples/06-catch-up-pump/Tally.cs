using Metatron.Projections;

namespace Metatron.Samples.CatchUpPump;

// A projection that tracks two things: its folded Position (the contract), and AppliedCount — how many
// times Apply has been called on this instance. AppliedCount is the teaching instrument: after a restart we
// build a fresh instance, so its AppliedCount reveals exactly how many events the resume folded. If the
// pump correctly resumes from the checkpoint, that count equals only the new tail, never the whole log.
internal sealed class Tally : IProjection
{
    public string Name => "demo.tally";

    public long Position { get; private set; }

    // NOT reset by Reset(): we want to observe applies across a Rebuild-to-checkpoint + a resume on the same
    // instance. (Position IS reset, per the IProjection contract.)
    public int AppliedCount { get; private set; }

    public void Reset() => Position = 0;

    public void Apply(EventEnvelope @event)
    {
        AppliedCount++;
        Position = @event.Sequence;
    }
}
