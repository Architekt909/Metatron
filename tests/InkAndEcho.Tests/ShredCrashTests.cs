using InkAndEcho.Bookbinder;
using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;

namespace InkAndEcho.Tests;

/*
  REGRESSION: shredding a finished chapter could CRASH the game, deterministically, exit 2.

  The Echo is a replay of the player's own past, running Lag turns behind. Shredding a finished chapter crypto-erases
  that chapter's streams - but the Echo may still be replaying it, and its next interaction then tries to APPEND to a
  stream that no longer has a key. Metatron correctly refuses:

      Stream scope 'chNN.door.main' was crypto-shredded; appending to a forgotten stream is refused
      (use a new stream)

  The library is right; the game did not catch it. The shred itself commits and the save survives, but the run
  aborts. It does NOT fire when the Echo's next move in the shredded chapter is only a step, which is why a casual
  playthrough misses it - and why this test first drives to a turn where the Echo's next move IS an interaction.

  Driven through the engine rather than the CLI: the crash needs a precise state - a finished chapter that the Echo is
  still inside, about to touch an object there - and a keystroke script cannot reliably steer there. On a revocable
  keystore the test builds itself, so the shred really destroys the chapter's keys on every machine.
*/
public sealed class ShredCrashTests
{
    [Fact]
    [Trait("Category", "Release")] // 38 s on the Mac, suite of 2026-11-09
    public void Shredding_a_chapter_the_echo_is_about_to_touch_sends_it_lost_instead_of_crashing()
    {
        const ulong Seed = 42;
        using var temp = new TempDir();
        using var store = StoreComposition.Open(
            temp.PathTo("book.db"), TestKeys.Revocable(), DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        var campaign = TestCampaign.StartOn(store, Seed, GameRules.DefaultScribeName);
        var pages = new PageCache(Seed);

        // THE PRECONDITION, asserted rather than hoped for: the Echo's next move is an interaction with an object in a
        // chapter the scribe has already left - the exact append the shred will orphan.
        var reached = campaign.PlayUntil(state =>
        {
            var next = EchoMind.Compute(state, state.Turn + 1, pages.For, Seed);
            return next.Kind == EchoIntentKind.Interact && next.Chapter < state.Scribe.Chapter;
        });
        reached.Should().BeTrue("seed {0} must reach a turn where the Echo is about to touch an object on a finished page", Seed);
        var doomed = EchoMind.Compute(campaign.State, campaign.State.Turn + 1, pages.For, Seed).Chapter;
        var turn = campaign.State.Turn + 1;

        // THE ASSERTION. Destroying the chapter the Echo is about to touch must not take the process down...
        var shred = () => campaign.Engine.PlayTurn(PlayerAction.Shred(doomed));
        shred.Should().NotThrow(
            "the Echo is about to touch an object in chapter {0}; the game must handle the library's refusal to append to"
            + " a shredded stream, not crash on it", doomed);

        // ...and the turn must complete the way the fiction says: the chapter is gone, and the Echo, whose past was
        // just erased, goes LOST on the scribe's floor rather than touching anything.
        campaign.State.Turn.Should().Be(turn, "the shred is a whole turn, Echo phase included");
        campaign.State.Scribe.ShreddedChapters.Should().Contain(doomed);
        store.ReadFrom(0).Where(e => string.Equals(e.Kind, GameEventKind.EchoLost, StringComparison.Ordinal))
            .Select(e => ((EchoLost)EventRegistry.PostRebinding().DeserializePayload(e.Kind, e.Payload)!).Turn)
            .Should().Contain(turn, "the Echo's move on the shred turn is a lost wander, not the orphaned interaction");
    }
}
