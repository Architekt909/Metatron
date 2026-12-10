using System.Globalization;
using InkAndEcho.Cli;
using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Verification;
using Metatron;
using Metatron.Serialization;
using Metatron.Testing;

namespace InkAndEcho.Tests;

/*
  THE SNARE, and the held paradox cursor (ADR-0080 DESIGN "Paradox"). No auto-play seed ever springs a snare
  (an optimal solver never re-touches an object at a 12-turn cadence), so this is the ONLY place the live
  ConcurrencyException -> paradox path — and the DESIGN promise that the cursor HOLDS — is proven.

  The scenario is engineered, not solved: the player PRESSES the same plate at turn 5 and again at turn 17
  (= 5 + Lag). Press/Move deliberately do not validate position (a test seam), so we can provoke the exact
  concurrency conflict deterministically without pathfinding a maze. At turn 17 the Echo replays turn 5's press
  while the player contests plate "1" that same turn — the game's ONE expected-version append throws, and the
  turn renders as a paradox. The cursor then HOLDS for SnareStallTurns and re-reads the blotted line: nothing
  is skipped.
*/
public sealed class ParadoxCursorTests
{
    private static readonly IEventSerializer Reader = EventRegistry.PostRebinding();

    [Fact]
    public void A_snare_holds_the_cursor_stalls_three_turns_then_re_reads_the_blotted_line()
    {
        var (_, echo, state) = RunSnareScenario();

        // 1. The snare fired at turn 17: the Echo replaying turn 5's press collided with the player's turn-17
        //    press on plate "1". We log the exception's OWN numbers, so this is a real ConcurrencyException.
        echo.Should().ContainSingle(e => string.Equals(e.Kind, GameEventKind.ParadoxBloomed, StringComparison.Ordinal) && TurnOf(e) == 17);

        // 2. The cursor HELD: exactly SnareStallTurns frozen turns (echo.stalled) at 18, 19, 20 — the Echo did
        //    not advance its replay while blotted. This is the "buys time" half of the promise.
        echo.Where(e => string.Equals(e.Kind, GameEventKind.EchoStalled, StringComparison.Ordinal)).Select(TurnOf)
            .Should().Equal(18, 19, 20)
            .And.HaveCount(GameRules.SnareStallTurns);

        // 3. NOTHING SKIPPED: the blotted line (turn 5) is RE-READ after the stall — an echo.acted whose
        //    ReplayOfTurn is 5 appears at turn 21 (and NOWHERE before it). Without the held cursor the Echo would
        //    have advanced past turn 5 during the stall and the press would have been lost forever.
        var reread = echo.Should().ContainSingle(e => string.Equals(e.Kind, GameEventKind.EchoActed, StringComparison.Ordinal) && ReplayOfTurn(e) == 5).Subject;
        TurnOf(reread).Should().Be(21);

        // 4. A snare buys time; it does not end the run.
        state.RunEnded.Should().BeFalse();
    }

    [Fact]
    public void The_snared_run_is_byte_identical_on_a_second_run()
    {
        // The whole point of the log-as-truth model: even a paradox is a pure function of the inputs. Two runs
        // of the identical engineered scenario produce a byte-identical event stream (the same claim the goldens
        // pin cross-platform, asserted here for the one path no seed reaches).
        var (first, _, _) = RunSnareScenario();
        var (second, _, _) = RunSnareScenario();
        ReplayParity.ToTrace(second).Should().Be(ReplayParity.ToTrace(first));
    }

    [Fact]
    public void Paradox_cursor_trace_and_end_state_are_byte_stable()
    {
        // The pack's required paradox-cursor golden: a committed cross-platform witness of the one path no auto
        // seed reaches — the snare, the three-turn hold (echo.stalled ×3), and the re-read of the blotted line.
        // A regression in the held cursor changes this trace and the golden fails. Re-baseline: METATRON_REBASELINE=1.
        var (all, _, state) = RunSnareScenario();
        ReplayOracle.VerifyTrace("inkandecho-paradox.ndjson", all, TraceMask.None);
        GoldenFile.VerifyText("inkandecho-paradox-state.txt", state.StateSnapshot());
    }

    [Fact]
    public void The_snare_exposes_the_colliding_versions_for_the_debug_line()
    {
        // The README claims a snare IS an optimistic-concurrency conflict; for that to be seen, the collision's
        // numbers must reach the screen, not only the log. They are folded, and the --debug line is built from them. Asserted against a REAL snared state rather than a
        // fabricated one, and against the LOGGED event rather than the same fields read twice.
        var (_, echo, state) = RunSnareScenario();

        var bloom = echo.Single(e => string.Equals(e.Kind, GameEventKind.ParadoxBloomed, StringComparison.Ordinal));
        var payload = (ParadoxBloomed)Reader.DeserializePayload(bloom.Kind, bloom.Payload)!;

        state.Echo.LastParadoxStream.Should().Be(payload.StreamId).And.NotBeEmpty("the stream that collided is what a developer needs to see");
        state.Echo.LastParadoxExpectedVersion.Should().Be(payload.ExpectedVersion);
        state.Echo.LastParadoxActualVersion.Should().Be(payload.ActualVersion);
        payload.ActualVersion.Should().NotBe(payload.ExpectedVersion, "a conflict is two DIFFERENT versions - equal numbers would prove nothing");

        var line = PlayCommand.ParadoxDebugLine(state);
        line.Should().Contain("optimistic concurrency")
            .And.Contain(payload.StreamId)
            .And.Contain(string.Create(CultureInfo.InvariantCulture, $"expected version {payload.ExpectedVersion}"))
            .And.Contain(string.Create(CultureInfo.InvariantCulture, $"found {payload.ActualVersion}"));
    }

    [Fact]
    public void The_paradox_numbers_stay_out_of_the_state_snapshot()
    {
        // The fold gained four fields, and Snapshot() is what the state goldens and the parity oracle compare
        // byte-for-byte. A render-only feature must not rewrite four committed fixtures, so this pins the
        // boundary directly rather than relying on the golden to notice later.
        var (_, _, state) = RunSnareScenario();

        state.Echo.LastParadoxStream.Should().NotBeEmpty("the snare did fire, so there is something that COULD leak");
        state.StateSnapshot().Should().NotContain("paradoxStream").And.NotContain("expectedVersion")
            .And.NotContain(state.Echo.LastParadoxStream, "no paradox field may reach the compared snapshot");
    }

    // Drive the engineered snare campaign on an in-memory log and return (full trace, echo-stream trace, state).
    private static (IReadOnlyList<EventEnvelope> All, IReadOnlyList<EventEnvelope> Echo, CampaignState State) RunSnareScenario()
    {
        var campaign = TestCampaign.Start(1, "Snare");
        var (log, state, engine) = (campaign.Log, campaign.State, campaign.Engine);

        for (var t = 1; t <= 22; t++)
        {
            var action = t is 5 or 17 ? PlayerAction.Press("1") : PlayerAction.Move(1, 0);
            engine.PlayTurn(action);
        }

        var all = log.ReadFrom(0);
        var echo = all.Where(e => string.Equals(e.StreamId, Streams.Echo, StringComparison.Ordinal)).ToList();
        return (all, echo, state);
    }

    private static int TurnOf(EventEnvelope e) => Reader.DeserializePayload(e.Kind, e.Payload) switch
    {
        EchoActed a => a.Turn,
        EchoDrifted d => d.Turn,
        EchoStalled s => s.Turn,
        ParadoxBloomed p => p.Turn,
        _ => -1,
    };

    private static int ReplayOfTurn(EventEnvelope e) =>
        Reader.DeserializePayload(e.Kind, e.Payload) is EchoActed a ? a.ReplayOfTurn : -1;
}
