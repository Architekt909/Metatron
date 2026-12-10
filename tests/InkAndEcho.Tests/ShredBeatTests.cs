using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Verification;
using Metatron;
using Metatron.Security;

namespace InkAndEcho.Tests;

/*
  The shred beat — the headline crypto-shredding mechanic on the REAL store. Shredding a finished chapter
  destroys its per-stream payload keys, so its events read as tombstones forever; appending to a shredded
  stream is refused; and the tamper-evident chain STAYS valid (it hashes the stored ciphertext, which the
  shred never touched — "erasure without amnesia about integrity").
*/
public sealed class ShredBeatTests
{
    [Fact]
    [Trait("Category", "Release")] // 24 s on the Mac, suite of 2026-11-09
    public void Shredding_a_finished_chapter_tombstones_its_streams_but_keeps_the_chain_valid()
    {
        using var temp = new TempDir();
        var keys = TestKeys.Revocable();
        var db = temp.PathTo("book.db");

        using var store = StoreComposition.Open(db, keys, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        var campaign = TestCampaign.StartOn(store, seed: 7);
        var (state, engine) = (campaign.State, campaign.Engine);
        campaign.PlayUntil(s => s.Scribe.Chapter >= 2);

        engine.IsOver.Should().BeFalse("the run must reach chapter 2 so chapter 1 is FINISHED and shreddable");
        state.Scribe.Chapter.Should().BeGreaterThanOrEqualTo(2);

        // Shred the finished chapter 1.
        engine.PlayTurn(PlayerAction.Shred(1));

        // Its action stream now reads as tombstones — the marker, not the events.
        var chapterOne = store.ReadStream("ch01");
        chapterOne.Should().NotBeEmpty();
        chapterOne.Should().OnlyContain(e => ShreddedPayload.IsShredded(e.Payload));

        // Appending to a shredded stream is refused (its key is gone).
        var append = () => store.Append(new EventData { StreamId = "ch01", Kind = "note", Payload = "{}", SchemaVersion = 1 });
        append.Should().Throw<InvalidOperationException>().WithMessage("*crypto-shredded*",
            "the refusal must be the shred's own, not any other InvalidOperationException");

        // The chain is STILL valid: it hashes stored ciphertext, which shredding never touched.
        store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "Release")] // 27 s on the Mac, suite of 2026-11-09
    public void Shredding_an_already_shredded_chapter_costs_no_turn_and_says_so()
    {
        // Pressing s again on a chapter that is already torn out must not append a DUPLICATE ChapterShredded and
        // spend a turn while every visible signal - no beat line, no ink change - says nothing happened: the Echo
        // would close in during the silence.
        using var temp = new TempDir();
        var db = temp.PathTo("book.db");
        using var store = StoreComposition.Open(db, TestKeys.Revocable(), DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        var campaign = TestCampaign.StartOn(store, seed: 7);
        var (state, engine) = (campaign.State, campaign.Engine);
        campaign.PlayUntil(s => s.Scribe.Chapter >= 2);

        state.Scribe.Chapter.Should().BeGreaterThanOrEqualTo(2, "chapter 1 must be finished to be shreddable");
        engine.PlayTurn(PlayerAction.Shred(state.Scribe.Chapter - 1));
        state.Scribe.ShreddedChapters.Should().Contain(state.Scribe.Chapter - 1);

        // The input layer names the reason, so the play loop can speak on the first press.
        var outcome = Cli.PlayerInput.Map(new MetatronGameKit.Cli.InputKey('s', ConsoleKey.S), state, engine.CurrentPage);
        outcome.Kind.Should().Be(Cli.InputOutcomeKind.Blocked);
        outcome.Reason.Should().Be(Cli.BlockReason.AlreadyShredded);

        // And the engine refuses it on its own, for the bot and tests that bypass the input layer.
        var turnBefore = state.Turn;
        var eventsBefore = store.ReadFrom().Count;
        engine.PlayTurn(PlayerAction.Shred(state.Scribe.Chapter - 1));
        state.Turn.Should().Be(turnBefore, "a repeat shred is not a turn");
        store.ReadFrom().Count.Should().Be(eventsBefore, "a repeat shred appends nothing");
    }
}
