using System.Linq;
using InkAndEcho.Composition;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Verification;
using Metatron.Projections;
using Metatron.Testing;

namespace InkAndEcho.Tests;

/*
  Two library capabilities as mechanics: the Rebinding (schema evolution mid-campaign — old v1 chapters keep
  folding, upcast at read, while new chapters write v2) and the margin-scrub (time-travel: RebuildEphemeral to
  any past sequence equals a fresh fold of that prefix).
*/
public sealed class EvolutionTests
{
    [Fact]
    public void A_run_that_reaches_the_rebinding_upcasts_every_v1_move_to_its_facing_and_refolds_to_the_live_state()
    {
        // The facing each step implies, from the page's own axes: y grows DOWN the page, so a step up it is north, and
        // a zero delta (a wait) faces nowhere. Written out here rather than taken from the game's own mapping, so an
        // upcaster that back-filled the wrong facing cannot agree with a copy of itself and pass.
        var facingOf = new Dictionary<(int Dx, int Dy), string>
        {
            [(0, -1)] = "north",
            [(1, 0)] = "east",
            [(0, 1)] = "south",
            [(-1, 0)] = "west",
            [(0, 0)] = "none",
        };

        for (ulong seed = 1; seed <= 100; seed++)
        {
            var (events, state, _) = ReplayParity.CanonicalRun(seed, "Auto");
            var hasRebound = events.Any(e => string.Equals(e.Kind, GameEventKind.EditionRebound, StringComparison.Ordinal));
            var v1Moves = events.Where(e => string.Equals(e.Kind, GameEventKind.ScribeMoved, StringComparison.Ordinal)).ToList();
            var hasV2 = events.Any(e => string.Equals(e.Kind, GameEventKind.ScribeMovedV2, StringComparison.Ordinal));
            if (!hasRebound || v1Moves.Count == 0 || !hasV2)
                continue;

            // THE UPCAST: every v1 move reads back as v2, carrying the facing its own delta implies. The live run and
            // the refold below both read through the same upcaster, so only this check can see a wrong back-fill.
            var reader = EventRegistry.PostRebinding();
            foreach (var e in v1Moves)
            {
                var move = reader.DeserializePayload(e.Kind, e.Payload).Should().BeOfType<ScribeMovedV2>(
                    "a v1 move is read as the current shape").Subject;
                move.Facing.Should().Be(facingOf[(move.Dx, move.Dy)],
                    "seed {0}, event {1}: a v1 move of ({2},{3}) faces the way it stepped", seed, e.Sequence, move.Dx, move.Dy);
            }

            // And a fresh fold of the mixed log lands on the live run's state: the fold saw one coherent path.
            var refold = new CampaignState(EventRegistry.PostRebinding());
            foreach (var e in events)
                refold.Apply(e);
            refold.StateSnapshot().Should().Be(state.StateSnapshot());
            return;
        }

        Assert.Fail("no seed in 1..100 reached the Rebinding (chapter 4) — the AutoScribe is caught too early to exercise it");
    }

    [Fact]
    public void Margin_scrub_at_a_past_sequence_equals_the_prefix_fold()
    {
        var log = new InMemoryEventLog(DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        ReplayParity.RunCampaign(7, "Auto", log, log, EventRegistry.PostRebinding(), EventRegistry.PreRebinding(), out _);
        var all = log.ReadFrom(0);
        all.Count.Should().BeGreaterThan(4);

        var midIndex = all.Count / 2;
        var throughSequence = all[midIndex - 1].Sequence;

        // Margin-scrub: rebuild an ephemeral state up to a past sequence (the free look at the past).
        var scrubbed = new Replayer(log).RebuildEphemeral(() => new CampaignState(EventRegistry.PostRebinding()), throughSequence);

        // It must equal a fresh fold of exactly that prefix — time-travel is exact.
        var prefix = new CampaignState(EventRegistry.PostRebinding());
        foreach (var e in all.Take(midIndex))
            prefix.Apply(e);

        scrubbed.StateSnapshot().Should().Be(prefix.StateSnapshot());
        scrubbed.Position.Should().Be(throughSequence);
    }

    [Fact]
    public void The_cartographer_lens_rebuilds_the_atlas_over_the_whole_log()
    {
        var log = new InMemoryEventLog(DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        ReplayParity.RunCampaign(7, "Auto", log, log, EventRegistry.PostRebinding(), EventRegistry.PreRebinding(), out _);

        // Buying a lens = registering it + ONE Replayer.Rebuild over the whole existing log (the demo beat).
        var lens = new CartographerLens(EventRegistry.PostRebinding());
        new Replayer(log).Rebuild(lens);

        lens.VisitedTiles(1).Should().NotBeEmpty("the atlas re-mines every movement event the player already wrote");
        lens.IsBlotted(1).Should().BeFalse("chapter 1 was not shredded in this run");
    }
}
