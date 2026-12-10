using InkAndEcho.Bookbinder;
using InkAndEcho.Cli;
using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Rendering;
using Metatron;
using MetatronGameKit.Cli;
using MetatronGameKit.Rng;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Tests;

/*
  "MONKEY PLAY" — drive the game the way a HUMAN does (through Cli/PlayerInput.Map, the real input surface),
  mashing random keys, and assert the invariants a player should never be able to break. This is the tier the
  v1 suite lacked: every v1 test drove the AutoScribe (a BFS bot that only ever makes legal moves) or the
  engine directly, so NOTHING exercised the human input path — which is exactly why the "walk through walls /
  off the map edge" bug shipped. These tests drive that path.

  Determinism: the "randomness" is a seeded SplitMix64 draw, so a failure is perfectly reproducible (no flaky).
*/
public sealed class MonkeyPlayTests
{
    // The keys a player actually mashes: the four movement arrows (a step DOES whatever it lands on), shred (s),
    // a deliberate wait (space), and a couple of now-meaningless letters (t, p) to prove dead keys are safely
    // rejected. 'q' (quit) is intentionally excluded so a run doesn't end early on a random keystroke.
    private static readonly InputKey[] KeyPool =
    [
        new('\0', ConsoleKey.UpArrow), new('\0', ConsoleKey.DownArrow),
        new('\0', ConsoleKey.LeftArrow), new('\0', ConsoleKey.RightArrow),
        new('s', ConsoleKey.None), new(' ', ConsoleKey.None),
        new('t', ConsoleKey.None), new('p', ConsoleKey.None),
    ];

    [Trait("Category", "Property")]
    [Fact]
    public void The_scribe_never_leaves_the_floor_no_matter_what_keys_are_mashed()
    {
        for (ulong seed = 1; seed <= 40; seed++)
        {
            var rng = new SplitMix64Rng(seed);
            var engine = FreshGame(seed, "Monkey");

            for (var step = 0; step < 300 && !engine.IsOver; step++)
            {
                var key = KeyPool[(int)(rng.NextUInt64() % (ulong)KeyPool.Length)];
                var outcome = PlayerInput.Map(key, engine.State, engine.CurrentPage);
                if (outcome.Kind != InputOutcomeKind.Act)
                    continue; // Blocked (illegal) or Quit — no turn is played

                // The barriers as they stand BEFORE the turn: a door opened by this very step (the key is held) is
                // legitimately entered, but a shut gate or a door with no key never is.
                var before = engine.CurrentPage;
                var chapter = engine.State.Scribe.Chapter;
                var shut = ShutBarriers(before, engine.State);
                engine.PlayTurn(outcome.Action);

                // THE INVARIANT: whatever a player presses, the scribe stays on a walkable, in-bounds tile.
                // You cannot walk through a wall, off the edge of the map, or through a shut door or gate.
                var page = engine.CurrentPage;
                var at = engine.State.Scribe.Position;
                page.Grid.IsFloor(at).Should().BeTrue(
                    "seed {0} step {1}: the scribe stands on a non-floor / off-grid tile ({2},{3})",
                    seed, step, at.X, at.Y);
                if (engine.State.Scribe.Chapter == chapter)
                {
                    shut.Should().NotContain(at,
                        "seed {0} step {1}: the scribe walked onto ({2},{3}), a door or gate that was shut to it",
                        seed, step, at.X, at.Y);
                }
            }
        }
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Human_play_produces_a_log_that_refolds_to_the_same_state()
    {
        // Whatever the monkey does, the log it writes is honest: a fresh fold of it lands on the exact live
        // state (P1 parity through the human input path, not just the bot path).
        for (ulong seed = 1; seed <= 25; seed++)
        {
            var rng = new SplitMix64Rng(seed);
            var (engine, log) = FreshGameWithLog(seed, "Monkey");
            for (var step = 0; step < 150 && !engine.IsOver; step++)
            {
                var outcome = PlayerInput.Map(KeyPool[(int)(rng.NextUInt64() % (ulong)KeyPool.Length)], engine.State, engine.CurrentPage);
                if (outcome.Kind == InputOutcomeKind.Act)
                    engine.PlayTurn(outcome.Action);
            }

            var refolded = new CampaignState(EventRegistry.PostRebinding());
            foreach (var e in log.ReadFrom(0))
                refolded.Apply(e);
            refolded.StateSnapshot().Should().Be(engine.State.StateSnapshot(), "seed {0}: a fresh fold of the played log must equal the live state", seed);
        }
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Mashing_junk_keys_never_crashes_leaks_an_escape_or_ragged_frame()
    {
        // Adversarial: a name that tries to inject ANSI, and a stream of arbitrary keystrokes (letters, digits,
        // punctuation, control chars). The game must never throw, the plain render must contain NO escape byte,
        // and every map row must be the same width (no ragged frame).
        const char esc = (char)27;
        var maliciousName = $"{esc}[2J{esc}[31mPWNED\t\b";
        var plain = TerminalProfile.Resolve(noColorFlag: true, quietFlag: false, outputRedirected: true, noColorEnv: false);

        for (ulong seed = 1; seed <= 15; seed++)
        {
            var rng = new SplitMix64Rng(seed);
            var engine = FreshGame(seed, maliciousName);
            for (var step = 0; step < 120 && !engine.IsOver; step++)
            {
                // A fully arbitrary keystroke: any char 0..127, and sometimes a random ConsoleKey too.
                var ch = (char)(rng.NextUInt64() % 128);
                var useArrow = rng.NextUInt64() % 3 == 0;
                var key = new InputKey(ch, useArrow ? ConsoleKey.UpArrow + (int)(rng.NextUInt64() % 4) : ConsoleKey.None);

                var act = () => PlayerInput.Map(key, engine.State, engine.CurrentPage);
                var outcome = act.Should().NotThrow("no keystroke may crash the input map").Subject;
                if (outcome.Kind == InputOutcomeKind.Act)
                    engine.PlayTurn(outcome.Action);

                var writer = new StringWriter();
                var render = () => PageRenderer.Render(writer, engine.CurrentPage, engine.State, plain);
                render.Should().NotThrow("no state may crash the renderer");

                var frame = writer.ToString();
                frame.Should().NotContain(esc.ToString(), "seed {0} step {1}: an escape byte leaked into a plain frame", seed, step);

                // The grid rows (every line but the trailing status line) must all be the same width.
                var lines = frame.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n');
                var gridRows = lines.Take(engine.CurrentPage.Grid.Height).ToList();
                gridRows.Select(r => r.Length).Distinct().Should().HaveCount(1, "seed {0} step {1}: the map frame is ragged", seed, step);
            }
        }
    }

    [Trait("Category", "Property")]
    [Theory]
    [InlineData(0UL)]
    [InlineData(ulong.MaxValue)]
    [InlineData(123456789UL)]
    public void Extreme_seeds_start_and_survive_a_mashing_without_crashing(ulong seed)
    {
        // Boundary seeds must generate a valid book and survive a monkey without an exception or a softlock hang.
        var rng = new SplitMix64Rng(seed ^ 0xA5A5A5A5A5A5A5A5);
        var engine = FreshGame(seed, "Edge");
        var run = () =>
        {
            for (var step = 0; step < 200 && !engine.IsOver; step++)
            {
                var outcome = PlayerInput.Map(KeyPool[(int)(rng.NextUInt64() % (ulong)KeyPool.Length)], engine.State, engine.CurrentPage);
                if (outcome.Kind == InputOutcomeKind.Act)
                    engine.PlayTurn(outcome.Action);
            }
        };
        run.Should().NotThrow();
    }

    [Fact]
    public void A_step_into_a_wall_or_off_the_map_is_blocked_and_a_step_onto_floor_is_allowed()
    {
        // Deterministic + maze-agnostic: at each seed's entry, every one of the four directions is classified,
        // and the outcome must match walkability exactly — Act onto open floor, Blocked into a wall or off the
        // grid. A legal step then lands the scribe exactly on that floor tile. Across ten mazes both cases occur.
        var arrows = new[]
        {
            (Key: ConsoleKey.UpArrow, Dx: 0, Dy: -1), (Key: ConsoleKey.RightArrow, Dx: 1, Dy: 0),
            (Key: ConsoleKey.DownArrow, Dx: 0, Dy: 1), (Key: ConsoleKey.LeftArrow, Dx: -1, Dy: 0),
        };
        var sawWall = false;
        var sawFloor = false;

        for (ulong seed = 1; seed <= 10; seed++)
        {
            var engine = FreshGame(seed, "Wall");
            var page = engine.CurrentPage;
            var pos = engine.State.Scribe.Position;

            foreach (var arrow in arrows)
            {
                var dest = new Point(pos.X + arrow.Dx, pos.Y + arrow.Dy);
                var isFloor = page.Grid.IsFloor(dest);
                var closedBarrier = isFloor && (dest == page.Lock.DoorTile || page.Gates.Any(g => dest == g.GateTile));
                var walkable = isFloor && !closedBarrier; // a wall, the edge, or a shut door/gate is not walkable
                PlayerInput.Map(new InputKey('\0', arrow.Key), engine.State, page).Kind
                    .Should().Be(walkable ? InputOutcomeKind.Act : InputOutcomeKind.Blocked,
                        "seed {0}: a step to ({1},{2}) [floor={3} closedBarrier={4}]", seed, dest.X, dest.Y, isFloor, closedBarrier);
                if (!isFloor)
                    sawWall = true; // a genuine wall / off-grid neighbour — the tile a missing legality check would walk onto
                sawFloor |= walkable;
            }

            var open = arrows.First(a =>
            {
                var d = new Point(pos.X + a.Dx, pos.Y + a.Dy);
                return page.Grid.IsFloor(d) && d != page.Lock.DoorTile && !page.Gates.Any(g => d == g.GateTile);
            });
            engine.PlayTurn(PlayerInput.Map(new InputKey('\0', open.Key), engine.State, page).Action);
            engine.State.Scribe.Position.Should().Be(new Point(pos.X + open.Dx, pos.Y + open.Dy), "a legal step lands on the destination floor tile");
        }

        sawWall.Should().BeTrue("across ten mazes at least one entry neighbour is a wall (the bug was walking into it)");
        sawFloor.Should().BeTrue("a maze entry always has an open neighbour");
    }

    [Fact]
    public void A_closed_door_or_gate_is_impassable_until_it_is_opened()
    {
        // The barrier half of walkability a raw IsFloor() check would miss: a shut door/gate tile IS floor on the
        // grid but must not be steppable until it is opened. (Fresh chapter 1: key not taken, plates unpressed.)
        var engine = FreshGame(1, "Barrier");
        var page = engine.CurrentPage;

        page.Grid.IsFloor(page.Lock.DoorTile).Should().BeTrue("a door tile is floor on the raw grid");
        PlayerInput.IsWalkable(engine.State, page, page.Lock.DoorTile).Should().BeFalse("a CLOSED door blocks the step");

        foreach (var gate in page.Gates)
            PlayerInput.IsWalkable(engine.State, page, gate.GateTile).Should().BeFalse("a CLOSED gate blocks the step");

        PlayerInput.IsWalkable(engine.State, page, page.Entry).Should().BeTrue("open floor is walkable");
        PlayerInput.IsWalkable(engine.State, page, new Point(-1, -1)).Should().BeFalse("off the grid is never walkable");
    }

    [Trait("Category", "Property")]
    [Fact]
    public void A_monkey_cannot_softlock_the_game_the_bot_can_still_finish()
    {
        // After any legal human mashing, the puzzle is still solvable: hand the game to the deterministic BFS
        // bot and it reaches a terminal state. (Pre-fix, an off-grid scribe broke the bot's pathfinding — so
        // this also guards against the wall bug re-opening a softlock.)
        for (ulong seed = 1; seed <= 12; seed++)
        {
            var rng = new SplitMix64Rng(seed);
            var engine = FreshGame(seed, "Monkey");
            for (var step = 0; step < 40 && !engine.IsOver; step++)
            {
                var outcome = PlayerInput.Map(KeyPool[(int)(rng.NextUInt64() % (ulong)KeyPool.Length)], engine.State, engine.CurrentPage);
                if (outcome.Kind == InputOutcomeKind.Act)
                    engine.PlayTurn(outcome.Action);
            }

            var guard = 0;
            while (!engine.IsOver && guard < TestCampaign.TurnCeiling)
            {
                engine.PlayTurn(AutoScribe.Decide(engine.State, engine.CurrentPage));
                guard++;
            }

            engine.IsOver.Should().BeTrue("seed {0}: the bot must still be able to finish after a human mashing", seed);
        }
    }

    [Fact]
    public void Stepping_onto_the_key_takes_it_in_the_same_turn_no_verb_needed()
    {
        // The heart of the "just walk" model: a Step onto an object DOES the thing. Drive to a tile ADJACENT to
        // the key (still keyless), then Step onto it — the key is taken by that one step, no separate 'take'.
        var engine = FreshGame(1, "Auto");
        var page = engine.CurrentPage;

        var guard = 0;
        while (!Adjacent(engine.State.Scribe.Position, page.Lock.KeyTile)
               && !engine.State.Scribe.HoldsKey(page.Lock.Id) && !engine.IsOver && guard++ < TestCampaign.TurnCeiling)
            engine.PlayTurn(AutoScribe.Decide(engine.State, engine.CurrentPage));

        engine.State.Scribe.HoldsKey(page.Lock.Id).Should().BeFalse("we stopped ADJACENT to the key, before taking it");
        var key = page.Lock.KeyTile;
        var pos = engine.State.Scribe.Position;
        engine.PlayTurn(PlayerAction.Step(key.X - pos.X, key.Y - pos.Y));

        engine.State.Scribe.Position.Should().Be(key, "the step moved us onto the key tile");
        engine.State.Scribe.HoldsKey(page.Lock.Id).Should().BeTrue("and the SAME step took the key — no verb, one turn");
    }

    [Fact]
    public void A_blocked_step_reports_why_so_a_repeat_bump_can_be_explained()
    {
        // The bump-hint foundation: a rejected step carries the REASON, so the play loop can speak a one-line
        // explanation on a repeat bump. Fresh chapter 1 (no key, plates unpressed): the shut door reports a
        // locked door, a shut gate a sealed gate, off-grid a wall, and open floor is not blocked at all.
        var engine = FreshGame(1, "Bump");
        var page = engine.CurrentPage;

        PlayerInput.BlockedReasonFor(engine.State, page, page.Lock.DoorTile).Should().Be(BlockReason.LockedDoor);
        foreach (var gate in page.Gates)
            PlayerInput.BlockedReasonFor(engine.State, page, gate.GateTile).Should().Be(BlockReason.SealedGate);
        PlayerInput.BlockedReasonFor(engine.State, page, new Point(-1, -1)).Should().Be(BlockReason.Wall);
        PlayerInput.BlockedReasonFor(engine.State, page, page.Entry).Should().Be(BlockReason.None);
    }

    // The tiles the scribe may not enter right now: each gate whose plate is unpressed, and the door while its key is not
    // held (a held key opens the door on the step onto it).
    private static HashSet<Point> ShutBarriers(Page page, CampaignState state)
    {
        var shut = page.Gates.Where(g => !state.Board.IsGateOpen(g.Id)).Select(g => g.GateTile).ToHashSet();
        if (!state.Board.IsDoorOpen(page.Lock.Id) && !state.Scribe.HoldsKey(page.Lock.Id))
            shut.Add(page.Lock.DoorTile);
        return shut;
    }

    private static bool Adjacent(Point a, Point b) => Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y) == 1;

    private static TurnEngine FreshGame(ulong seed, string name) => FreshGameWithLog(seed, name).Engine;

    private static (TurnEngine Engine, IEventLog Log) FreshGameWithLog(ulong seed, string name)
    {
        var campaign = TestCampaign.Start(seed, name);
        return (campaign.Engine, campaign.Log);
    }
}
