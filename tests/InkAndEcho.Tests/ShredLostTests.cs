using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Verification;
using Metatron.Serialization;

namespace InkAndEcho.Tests;

/*
  SHRED → the Echo LOSES THE THREAD (ADR-0080, the "stays lost" tuning). Shredding the chapter the Echo is still
  replaying tears out the pages it needs to read its own next step, so it stumbles onto YOUR current floor and
  wanders it, blind, for a bounded spell (ShredLostTurns) — the cursor frozen the whole time, so it re-locks far
  behind. This is the crypto-shred capability made FELT: the erased data really is unreadable, and you watch the
  antagonist lose you for it (at the cost of that chapter's ink).

  Seed 6 springs it from the bot's own play: the auto-scribe shreds chapter 1 as it enters chapter 3, and on
  this seed the Echo is STILL retracing chapter 1 when it does — so this is a real, reproducible fold that reaches
  echo.lost with no hand-built poke.
*/
public sealed class ShredLostTests
{
    private static readonly IEventSerializer Reader = EventRegistry.PostRebinding();

    [Fact]
    public void Shredding_the_chapter_the_Echo_is_replaying_sends_it_lost_on_your_floor_then_it_re_locks()
    {
        var (events, state, terminated) = ReplayParity.CanonicalRun(6, "Auto");
        terminated.Should().BeTrue();

        var echo = events.Where(e => string.Equals(e.StreamId, Streams.Echo, StringComparison.Ordinal)).ToList();
        var lost = echo.Where(e => string.Equals(e.Kind, GameEventKind.EchoLost, StringComparison.Ordinal)).ToList();

        // 1. A shred sends the Echo LOST for exactly the spell length — a bounded, felt stretch, not a flicker.
        lost.Should().HaveCount(GameRules.ShredLostTurns);

        // 2. The retired OFF-SCREEN drift never fires anymore — the blind path is the lost spell now.
        echo.Should().NotContain(e => string.Equals(e.Kind, GameEventKind.EchoDrifted, StringComparison.Ordinal),
            "the blind lagged turn is a lost spell on your floor now, not an invisible off-screen drift");

        // 3. It stumbles onto YOUR floor (chapter 3), not the torn-out chapter 1 — so the effect is VISIBLE.
        lost.Select(e => Lost(e).Chapter).Distinct().Should().Equal(3);

        // 4. A lost Echo WANDERS (more than one tile) and never leaves walkable floor.
        var page = Bookbinder.Bindery.Bind(3, new MetatronGameKit.Rng.SplitMix64Rng(6));
        lost.Select(e => new Bookbinder.Point(Lost(e).X, Lost(e).Y)).Distinct().Count()
            .Should().BeGreaterThan(1, "a lost Echo wanders — it does not sit still");
        foreach (var e in lost)
            page.Grid.IsFloor(new Bookbinder.Point(Lost(e).X, Lost(e).Y)).Should().BeTrue("the wander stays on floor");

        // 5. The spell ENDS in a re-lock (echo.acted) — the Echo re-finds your trail on the far side of the gap.
        var lastLostSeq = lost[^1].Sequence;
        echo.Where(e => e.Sequence > lastLostSeq && string.Equals(e.Kind, GameEventKind.EchoActed, StringComparison.Ordinal))
            .Should().NotBeEmpty("after the lost spell the Echo re-locks onto your trail");

        // 6. WHAT SEED 6 DOES. With a second pursuer closing as you descend, seed 6 is caught on the LAST page
        // despite the lead the shred bought. This pins what the seed does; the payoff claim -
        // a well-timed shred can still buy an escape - lives on a seed that carries it (the test below).
        state.Outcome.Should().Be(RunOutcome.Caught,
            "seed 6's shred still buys the lead assertions 1-5 measure, and the second pursuer catches it anyway");
        state.Scribe.Chapter.Should().Be(GameRules.Chapters, "on the last page, almost out");
    }

    [Fact]
    public void A_well_timed_shred_can_still_buy_an_escape()
    {
        // THE PAYOFF CLAIM, on a seed that carries it. Among the shredding seeds (those where seed % 3 == 0),
        // seed 30 walks away with chapter 1 torn out, and it is not the only one - so a shred still buys a winnable run,
        // which is the thing worth asserting.
        var (_, state, terminated) = ReplayParity.CanonicalRun(30, "Auto");

        terminated.Should().BeTrue();
        state.Scribe.ShreddedChapters.Should().Contain(1, "this is a shredding seed, which is the point");
        state.Outcome.Should().Be(RunOutcome.WalkedAway, "a well-timed shred still buys enough lead to escape");
        state.Scribe.Chapter.Should().Be(GameRules.Chapters, "all the way to the final page");
    }

    private static EchoLost Lost(Metatron.EventEnvelope e) => (EchoLost)Reader.DeserializePayload(e.Kind, e.Payload)!;
}
