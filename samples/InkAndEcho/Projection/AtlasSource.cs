using InkAndEcho.Events;
using Metatron;
using Metatron.Projections;

namespace InkAndEcho.Projection;

/*
  AtlasSource — how the play loop gets an atlas that agrees with the log.

  A seam and not a closure in the play loop, so a test can reach it. A lens built once and never updated would omit
  every tile walked since the unlock, draw a freshly entered chapter as "0 tiles walked" over an empty maze, and
  keep drawing a chapter shredded after the build as if it were intact — contradicting the crypto-shredding
  guarantee the sample exists to demonstrate. So the atlas is caught up on every look.

  The contract it leans on: a projection's Position is the last sequence it applied, ReadFrom(afterSequence) returns
  everything after it, and CartographerLens.Apply handles a late ChapterShredded by dropping that chapter's atlas and
  blotting it. So a catch-up is O(events since you last looked), and it is order-identical to a full fold.
*/
internal static class AtlasSource
{
    // Null until the lens is owned. The first call folds the whole log (the demo beat: a question asked late,
    // answered from history already written); every later call applies only what happened since.
    internal static CartographerLens? CatchUp(CartographerLens? atlas, IEventLog log, bool owned)
    {
        ArgumentNullException.ThrowIfNull(log);
        if (!owned)
            return null;

        if (atlas is null)
        {
            var built = new CartographerLens(EventRegistry.PostRebinding());
            new Replayer(log).Rebuild(built);
            return built;
        }

        foreach (var later in log.ReadFrom(atlas.Position))
            atlas.Apply(later);
        return atlas;
    }
}
