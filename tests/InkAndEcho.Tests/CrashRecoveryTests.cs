using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Verification;
using Metatron;
using Metatron.Testing;

namespace InkAndEcho.Tests;

/*
  Crash recovery is fold-phase detection, and it must be byte-identical to a run that never crashed. This
  simulates the nastiest safe interruption — the process dies AFTER the player's atomic batch commits but
  BEFORE the Echo replies — then reboots, rebuilds the fold, resumes, and finishes. The final log must equal
  the uninterrupted run's. (The real out-of-process kill test is in PlayTests; this proves the recovery
  logic itself on the in-memory log.)
*/
public sealed class CrashRecoveryTests
{
    [Fact]
    public void A_crash_between_the_player_batch_and_the_echo_phase_resumes_byte_identical()
    {
        const ulong seed = 7;

        // Reference: an uninterrupted canonical run.
        var (reference, _, _) = ReplayParity.CanonicalRun(seed, "Auto");

        // Crash run: play past the Echo's appearance, crash after a player batch, reboot, resume, finish.
        var campaign = TestCampaign.Start(seed);
        campaign.PlayUntil(state => state.Turn >= GameRules.Lag + 2);
        campaign.Engine.IsOver.Should().BeFalse("the run must reach past the Echo's appearance to crash mid-turn");

        // CRASH: the player's batch lands; the Echo phase never runs.
        campaign.Engine.PlayerBatchOnly(AutoScribe.Decide(campaign.State, campaign.Engine.CurrentPage));

        // Reboot: rebuild the fold from the log, resume (completes the missing Echo phase), continue to the end.
        var resumed = campaign.Reboot();
        resumed.PlayToTheEnd().Should().BeTrue("the recovered run should still reach a terminal state");
        ReplayParity.ToTrace(campaign.Log.ReadFrom(0)).Should().Be(ReplayParity.ToTrace(reference), "recovery must be byte-identical to the never-crashed run");
    }

    /*
      The opening is one atomic batch: a process killed while the run starts leaves either nothing or a book already
      in chapter 1. The writer here lets the first append through and fails the second.
    */
    [Fact]
    public void A_crash_while_the_run_starts_never_leaves_a_book_with_no_chapter()
    {
        const ulong seed = 7;
        var log = new InMemoryEventLog(DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        var dying = new FailingOnSecondAppend(log);
        var state = new CampaignState(EventRegistry.PostRebinding());
        var engine = new TurnEngine(dying, log, EventRegistry.PreRebinding(), state, seed, DeterministicProfile.RunId(seed));

        try
        {
            engine.Start("Auto");
        }
        catch (SimulatedCrashException)
        {
            // The simulated kill.
        }

        var reopened = new CampaignState(EventRegistry.PostRebinding());
        foreach (var envelope in log.ReadFrom(0))
            reopened.Apply(envelope);
        var reopenedEngine = new TurnEngine(log, log, EventRegistry.PreRebinding(), reopened, seed, DeterministicProfile.RunId(seed));
        if (reopened.Position == 0)
            reopenedEngine.Start("Auto");
        else
            reopenedEngine.Resume();

        reopened.Scribe.Chapter.Should().Be(1, "a reopened book must be playable, never stuck with the run started and no chapter entered");
    }

    private sealed class FailingOnSecondAppend(IEventWriter inner) : IEventWriter
    {
        private int _calls;

        public EventEnvelope Append(EventData data) => Guarded(() => inner.Append(data));

        public EventEnvelope Append(EventData data, long expectedStreamVersion) => Guarded(() => inner.Append(data, expectedStreamVersion));

        public IReadOnlyList<EventEnvelope> Append(IReadOnlyList<EventData> batch) => Guarded(() => inner.Append(batch));

        private T Guarded<T>(Func<T> append) =>
            ++_calls == 2 ? throw new SimulatedCrashException() : append();
    }

    private sealed class SimulatedCrashException : Exception
    {
        public SimulatedCrashException()
            : base("simulated crash on the second append")
        {
        }

        public SimulatedCrashException(string message)
            : base(message)
        {
        }

        public SimulatedCrashException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    /*
      The randomized crash-resume sweep: don't reason about recovery — PLAY it and kill it at
      many points. Across a range of seeds × a spread of crash turns (before the Echo appears, at its arrival,
      and mid-chase) × both crash phases (a clean turn boundary, and a player-batch-landed-echo-phase-missing
      mid-turn), the recovered run's ENTIRE log must equal the never-crashed run's, byte for byte. This is the
      in-process half; the out-of-process half is a real process kill (PlayTests). Property-traited so it rides
      the full gate, not the fast one.

      The seeds run in parallel: each crash run owns its in-memory log, so they are independent and prove what
      one-at-a-time would. A red run names every failing seed.
    */
    [Trait("Category", "Property")]
    [Fact]
    public void Crashing_at_any_turn_or_phase_resumes_byte_identical_across_many_seeds()
    {
        var failures = Sweep.FailuresOf(Sweep.Seeds(1, 12), seed =>
        {
            var (reference, _, terminated) = ReplayParity.CanonicalRun(seed, "Auto");
            terminated.Should().BeTrue("seed {0} must reach a terminal state to be a valid crash target", seed);
            var expected = ReplayParity.ToTrace(reference);

            // Crash turns chosen to straddle the Echo's appearance (Lag = 12) and the mid-chase, plus turn 1.
            foreach (var crashTurn in new[] { 1, GameRules.Lag, GameRules.Lag + 1, GameRules.Lag + 8, 25 })
            {
                foreach (var midTurnCrash in new[] { false, true })
                {
                    CrashAndRecover(seed, crashTurn, midTurnCrash).Should().Be(expected,
                        "a crash on seed {0} at turn {1} ({2}) must recover byte-identical", seed, crashTurn, midTurnCrash ? "mid-turn" : "clean boundary");
                }
            }
        });

        failures.Should().BeEmpty();
    }

    /*
      A lost spell closes each Echo turn with `echo.lost`, and recovery must read that close as a finished Echo
      phase. Seed 6 shreds chapter 1 while the Echo is still replaying it, so the bot's own play reaches the spell
      (ShredLostTests pins that). The process stops at a clean turn boundary on the spell's first turn and on its
      last one (the last is where a re-run turn would grant a second spell), the game reboots from the log and
      resumes. The resumed state must equal a fresh fold of the same log, and the finished run must equal the one
      that never stopped.
    */
    [Theory]
    [InlineData(GameRules.ShredLostTurns)]
    [InlineData(1)]
    public void Resuming_during_a_lost_spell_matches_a_fresh_read_of_the_log(int lostTurnsRemainingAtCrash)
    {
        const ulong seed = 6;
        var (reference, _, _) = ReplayParity.CanonicalRun(seed, "Auto");

        var campaign = TestCampaign.Start(seed);
        campaign.PlayUntil(state => state.Echo.LostTurnsRemaining == lostTurnsRemainingAtCrash);
        campaign.Engine.IsOver.Should().BeFalse("seed 6 must reach its lost spell before the run ends");

        var resumed = campaign.Reboot();
        var rebuilt = resumed.State;

        var freshRead = new CampaignState(EventRegistry.PostRebinding());
        foreach (var e in campaign.Log.ReadFrom(0))
            freshRead.Apply(e);
        // The whole captured state, not only StateSnapshot(): the lost-spell counter and the recovery watermarks are
        // not in the one-line snapshot, and they are what a double fold corrupts.
        rebuilt.CaptureState().Should().Equal(freshRead.CaptureState(), "a resume must not fold a stored event a second time");
        rebuilt.Echo.LostTurnsRemaining.Should().Be(lostTurnsRemainingAtCrash, "the lost spell must not wind down while nobody played");

        resumed.PlayToTheEnd();
        ReplayParity.ToTrace(campaign.Log.ReadFrom(0)).Should().Be(ReplayParity.ToTrace(reference), "a resumed lost spell must play out exactly as the uninterrupted one");
    }

    // Play `crashTurn` full turns, optionally CRASH mid-turn (player batch lands, the Echo phase dies), then
    // reboot from the log ALONE (fold + Resume) and finish. Returns the recovered run's full trace.
    private static string CrashAndRecover(ulong seed, int crashTurn, bool midTurnCrash)
    {
        var campaign = TestCampaign.Start(seed);
        campaign.PlayUntil(state => state.Turn >= crashTurn);
        if (!campaign.Engine.IsOver && midTurnCrash)
            campaign.Engine.PlayerBatchOnly(AutoScribe.Decide(campaign.State, campaign.Engine.CurrentPage));

        campaign.Reboot().PlayToTheEnd();
        return ReplayParity.ToTrace(campaign.Log.ReadFrom(0));
    }
}
