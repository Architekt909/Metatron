using InkAndEcho.Bookbinder;
using InkAndEcho.Projection;

namespace InkAndEcho.Engine;

/*
  AutoScribe — the deterministic bot that plays a whole campaign for the selfcheck/oracle. It is NOT a game AI
  and NOT a pathfinder shipped as a feature (the Echo never pathfinds — it replays); it is a test harness that
  solves the generated puzzle so the run reaches a deterministic terminal state (walked away or caught) on every
  seed. "Finish the campaign" means terminate cleanly with no softlock — not necessarily win (an efficient bot
  can still be caught by its own Echo; that is a valid, deterministic outcome, exactly as DragonSlime's
  AutoPlayer plays to death).

  The policy is a fixed priority (so it is a pure function of the fold — no RNG needed, hence deterministic):
    at the final page                   -> walk away (the ending)
    otherwise                           -> BFS one Step toward the current objective, around closed barriers.
  Because a Step does the thing it lands on (take/unlock/press/descend — see TurnEngine.BuildStep), the bot needs
  no separate action verbs: it just navigates onto the key, each plate, then the stairs (routing through the
  door once the key is held, since a Step opens it). Objectives complete in order (key -> plates -> stairs), each
  start-reachable by the generator's invariants, so the bot always makes progress.
*/
internal static class AutoScribe
{
    // The bot's shred policy, which exercises the crypto-shred path on a deterministic third of the seeds. Two
    // different threes: the chapter whose entry triggers the shred, and the one-seed-in-N rate.
    private const int ShredOnEnteringChapter = 3;
    private const int ShredOneSeedIn = 3;
    private const int ChapterToShred = 1;

    internal static PlayerAction Decide(CampaignState state, Page page, bool chooseRite = false)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(page);

        var pos = state.Scribe.Position;
        var board = state.Board;
        var scribe = state.Scribe;

        // At the final page the Archivist offers the ending, and the bot walks away unless the caller asks for the
        // Rite. The parameter is optional with a walk-away default because every existing caller already means
        // walk-away. The parity legs wire no revoke scope (ReplayParity passes none), so a Rite there appends a
        // walk-away ending; `play` wires a real revoke that destroys keys, which is why the Rite is opt-in.
        if (state.FinalPageReached)
            return chooseRite ? PlayerAction.Rite : PlayerAction.WalkAway;

        // On entering chapter 3, one third of seeds (deterministically) shred chapter 1 — a finished chapter,
        // so it never softlocks — to exercise the crypto-shred path (and blind the Echo through the gap). Fires
        // once: after it, chapter 1 is in the shredded set and the guard falls through to navigation.
        if (scribe.Chapter == ShredOnEnteringChapter && pos == page.Entry && state.Seed % ShredOneSeedIn == 0
            && !scribe.ShreddedChapters.Contains(ChapterToShred))
            return PlayerAction.Shred(ChapterToShred);

        var target = NextTarget(page, board, scribe);
        var closed = ClosedBarrier(page, board, scribe);

        // Survival — never end the turn on a tile a pursuer lands on this turn (that is the catch). Each pursuer
        // retraces our own logged trail, so its next tile is our own position some turns ago, and a naive shortest
        // path backtracks straight into it. So the threat tiles are temporary walls and BFS routes around them: a
        // ladder of three rungs. Avoid both pursuers; else avoid the nearer one (the one about to reach us first is
        // the one worth dodging); else take the direct path and be caught deterministically, which is the genuine
        // loss a human would face and a valid terminal state.
        var threat = EchoNextTile(state);
        // Next turn's shadow tile, not this one's. The catch after this move tests where the shadow stands on the
        // turn the move creates, because the player's batch advances the turn before CheckCatch runs. The history
        // it needs always exists, because the offset is never below 14.
        var shadow = state.Scribe.ShadowAt(state.Turn + 1);
        var nearer = Nearer(pos, threat, shadow);
        var step = BfsFirstStep(page.Grid, pos, target, Avoiding(closed, threat, shadow))
                ?? BfsFirstStep(page.Grid, pos, target, Avoiding(closed, nearer, null))
                ?? BfsFirstStep(page.Grid, pos, target, closed);

        return step is { } d ? PlayerAction.Step(d.Dx, d.Dy) : PlayerAction.Wait;
    }

    // Treat up to two pursuer tiles as temporary walls, so BFS routes around them.
    private static Func<Point, bool> Avoiding(Func<Point, bool> closed, Point? first, Point? second) =>
        p => closed(p) || p == first || p == second;

    // Which pursuer reaches us first, by Manhattan distance - the one worth dodging when we cannot dodge both.
    // A tie goes to the Echo, which is the one that moves every turn.
    private static Point? Nearer(Point pos, Point? echo, Point? shadow)
    {
        if (echo is not { } e)
            return shadow;
        if (shadow is not { } s)
            return echo;
        return Distance(pos, e) <= Distance(pos, s) ? echo : shadow;
    }

    private static int Distance(Point a, Point b) => Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y);

    // The tile the Echo will occupy this turn IF it can catch us — i.e. it has appeared and is in OUR chapter,
    // where it replays our logged position from its held cursor. Null otherwise (asleep, an earlier chapter, or
    // a blind turn with nothing to replay). Pure fold read — no seed or map needed, so the bot stays lightweight.
    private static Point? EchoNextTile(CampaignState state)
    {
        if (!state.Echo.HasAppeared || state.Echo.EchoChapter != state.Scribe.Chapter)
            return null;
        return state.Scribe.PositionAt(state.Echo.NextReplayTurn);
    }

    // The current objective tile, in the order the puzzle enforces. The door is NOT a target: once the key is
    // held it stops being a closed barrier, so the walk to the stairs routes through it and the Step onto it
    // opens it. (Mirrors Hud.Objective so the panel and the bot always agree on "what next".)
    private static Point NextTarget(Page page, ChapterBoard board, ScribeProjection scribe)
    {
        if (!scribe.HoldsKey(page.Lock.Id))
            return page.Lock.KeyTile;

        foreach (var gate in page.Gates)
        {
            if (!board.IsGateOpen(gate.Id))
                return gate.PlateTile; // step on the plate → its gate latches open
        }

        return page.Stairs;
    }

    // Which barrier tiles BFS must route around right now: each gate whose plate is unpressed, and the door only
    // while the key is not yet held (a held-key door is passable — the Step onto it unlocks it). This is the
    // exact rule PlayerInput.BlockedReasonFor applies for the human, so bot and human agree on legality.
    private static Func<Point, bool> ClosedBarrier(Page page, ChapterBoard board, ScribeProjection scribe)
    {
        var closed = new HashSet<Point>();
        if (!board.IsDoorOpen(page.Lock.Id) && !scribe.HoldsKey(page.Lock.Id))
            closed.Add(page.Lock.DoorTile);
        foreach (var gate in page.Gates)
        {
            if (!board.IsGateOpen(gate.Id))
                closed.Add(gate.GateTile);
        }

        return closed.Contains;
    }

    // BFS shortest path from `from` to `to` around blocked tiles; returns the delta of the first step (or null
    // if unreachable / already there). Deterministic: the neighbor order is fixed, so ties resolve the same way.
    private static (int Dx, int Dy)? BfsFirstStep(PageGrid grid, Point from, Point to, Func<Point, bool> blocked)
    {
        if (from == to)
            return null;

        var came = new Dictionary<Point, Point> { [from] = from };
        var queue = new Queue<Point>();
        queue.Enqueue(from);
        var found = false;
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur == to)
            {
                found = true;
                break;
            }

            foreach (var n in grid.Neighbors(cur))
            {
                if (grid.IsFloor(n) && !blocked(n) && came.TryAdd(n, cur))
                    queue.Enqueue(n);
            }
        }

        if (!found)
            return null;

        var step = to;
        while (came[step] != from)
            step = came[step];
        return (step.X - from.X, step.Y - from.Y);
    }
}
