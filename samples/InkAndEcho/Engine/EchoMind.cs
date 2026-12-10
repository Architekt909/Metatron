using InkAndEcho.Bookbinder;
using InkAndEcho.Projection;
using MetatronGameKit.Rng;

namespace InkAndEcho.Engine;

// What the Echo intends to do this turn — computed purely from the fold, with no I/O and no appends. The engine
// turns an intent into logged events.
internal enum EchoIntentKind
{
    Dormant,  // not enough turns have passed for the Echo to have appeared
    Replay,   // step onto the tile the player stood on `Lag` turns ago
    Interact, // re-touch the object the player touched `Lag` turns ago (the snare/paradox source)
    Stalled,  // a snare is holding the cursor: frozen in the ink-blot this turn, re-reads the held line after
    Lost,     // you shredded the chapter it was replaying: it wanders your floor, blind, then re-locks far behind
}

internal readonly record struct EchoIntent(EchoIntentKind Kind, int Chapter, Point Target, string ObjectSuffix, int ReplayOfTurn);

/*
  EchoMind — the antagonist, distilled to a pure function: (fold state, turn) -> EchoIntent. This is the whole
  reason the Echo is honest: it derives entirely from the seed and the log, so the replay oracle and the fiction
  agree. No randomness that isn't seed-derived, no reaching into the present it shouldn't see.

  The rule is short: the Echo does what the player did `Lag` turns ago. Its target tile is literally the
  player's own position from `Lag` turns ago (PositionAt), and if that turn was an object interaction, the Echo
  re-touches that same object stream (which is where a snare can fire). If the lagged turn is blind — its
  chapter was shredded, so PositionAt/Lookup return nothing — the Echo can't know what to do, so it starts a
  lost spell: it stumbles onto your current floor and wanders it, one seed-derived step a turn, for
  ShredLostTurns turns, then re-locks onto your trail. A lost Echo never touches objects (it cannot name what it
  cannot read), which is the by-construction guarantee that a tombstoned turn never produces an object append.
*/
internal static class EchoMind
{
    // Compute the Echo's intent for `turn`. `pageFor` supplies a chapter's map (needed to keep a lost wander on
    // walkable tiles); it is pure data, so the whole function stays pure.
    internal static EchoIntent Compute(CampaignState state, int turn, Func<int, Page> pageFor, ulong seed)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(pageFor);

        // The Echo appears once a full Lag of turns exists to trail (turn > Lag). Before it appears it is dormant.
        if (turn <= GameRules.Lag)
            return new EchoIntent(EchoIntentKind.Dormant, 0, default, string.Empty, 0);

        // If a snare is still holding the cursor, the Echo is frozen in the ink-blot this turn (it neither
        // replays nor advances). Only after the stall clears does NextReplayTurn re-read the held line.
        if (state.Echo.StallTurnsRemaining > 0)
            return new EchoIntent(EchoIntentKind.Stalled, state.Echo.EchoChapter, state.Echo.EchoPosition, string.Empty, 0);

        // A lost spell is running (you shredded the chapter it was replaying): keep wandering your current floor,
        // blind, until the last lost turn — then re-lock onto your trail at this floor's start (far behind). The
        // cursor stays frozen through the whole spell, which is what makes shredding buy real ground.
        if (state.Echo.LostTurnsRemaining > 1)
            return LostWander(state, pageFor, seed, turn, state.Echo.EchoPosition);
        if (state.Echo.LostTurnsRemaining == 1)
            return Reacquire(state, pageFor, seed, turn);

        // The turn to replay comes from the folded cursor, not `turn - Lag`: with no snare the two are identical,
        // but a snare holds the cursor so the Echo falls further behind and re-reads what it was snared on.
        var replayTurn = state.Echo.NextReplayTurn;
        var replay = state.Echo.Lookup(replayTurn);
        var pastPosition = state.Scribe.PositionAt(replayTurn);

        // Blind: the lagged turn's chapter was shredded (Lookup null) or its position was never folded
        // (PositionAt null). Either way the Echo cannot read its own next step — it loses the thread: it stumbles
        // onto your current floor and wanders it, lost, for a bounded spell (see EchoLost / ShredLostTurns).
        if (replay is not { } r || pastPosition is not { } target)
            return EnterLost(state, pageFor, seed, turn);

        return r.Action.Kind == EchoActionKind.Interact
            ? new EchoIntent(EchoIntentKind.Interact, r.Chapter, target, r.Action.Target, replayTurn)
            : new EchoIntent(EchoIntentKind.Replay, r.Chapter, target, string.Empty, replayTurn);
    }

    // The first lost turn: the Echo stumbles onto your current floor at its entrance and takes one blind step.
    private static EchoIntent EnterLost(CampaignState state, Func<int, Page> pageFor, ulong seed, int turn) =>
        LostWander(state, pageFor, seed, turn, pageFor(state.Scribe.Chapter).Entry);

    // A lost wander: one seed-derived step over the current floor from `from`. Lost = on your map, visible,
    // aimless — the opposite of the directed retrace, which is exactly the breathing room a shred buys.
    private static EchoIntent LostWander(CampaignState state, Func<int, Page> pageFor, ulong seed, int turn, Point from)
    {
        var chapter = state.Scribe.Chapter;
        var target = WanderStep(pageFor(chapter).Grid, from, seed, turn);
        return new EchoIntent(EchoIntentKind.Lost, chapter, target, string.Empty, 0);
    }

    // The last lost turn: the Echo re-locks onto your trail at the first readable turn on the far side of the
    // torn-out pages (just past the shredded gap its frozen cursor is stuck in). Falls back to one more wander
    // if — impossibly — nothing past the gap is readable yet.
    //
    // A re-lock can leave the Echo closer than it was, not only further behind. Two forces act at once and pull
    // opposite ways: the frozen cursor loses the whole lost spell of ground (pushing the Echo back), while
    // NextReadableTurnAfter skips every turn of the torn-out chapter in one step (pulling it in). The net can go
    // either way: an effective lag of 12 can fall to 10, then 9, across two shreds, and the tighter lag is what
    // catches the player. The HUD shows the effective lag, so a player who shreds can watch this number move.
    private static EchoIntent Reacquire(CampaignState state, Func<int, Page> pageFor, ulong seed, int turn)
    {
        if (state.Echo.NextReadableTurnAfter(state.Echo.NextReplayTurn - 1) is int t
            && state.Scribe.PositionAt(t) is { } pos
            && state.Echo.Lookup(t) is { } r)
            return new EchoIntent(EchoIntentKind.Replay, r.Chapter, pos, string.Empty, t);
        return LostWander(state, pageFor, seed, turn, state.Echo.EchoPosition);
    }

    // One seed-derived step over walkable neighbors of `from`, or `from` itself if boxed in. Pure and stable:
    // the neighbor scan order is fixed and the draw is keyed on (seed, turn), so replay/resume reproduce it.
    private static Point WanderStep(PageGrid grid, Point from, ulong seed, int turn)
    {
        var options = new List<Point>();
        foreach (var n in grid.Neighbors(from))
        {
            if (grid.IsFloor(n))
                options.Add(n);
        }

        if (options.Count == 0)
            return from;

        options.Sort(PointScanOrder.Instance); // the tie-break every draw in the game uses
        var pick = (int)(new SplitMix64Rng(seed).DeriveChild((ulong)turn).NextUInt64() % (ulong)options.Count);
        return options[pick];
    }
}
