namespace InkAndEcho.Engine;

/*
  GameRules — every tuning knob in one place, so the whole campaign is a pure function of the seed and these
  constants. Nothing here is drawn from the RNG; the RNG decides layout and outcomes within these bounds.

  The pressure in Ink & Echo is spatial, not statistical. The Echo's lag stays a constant 12 turns and chapters
  ramp by getting larger, mazier (fewer loops) and gated by more plate/gate choreography — and a second pursuer
  closes the distance as you descend: a shadow of you from far further back, whose offset tightens by two turns
  per chapter. ADR-0089 records why the ramp has a second mechanism, and why the shadow is derived rather than
  recorded.
*/
internal static class GameRules
{
    // One campaign = one encrypted database = this many chapters.
    internal const int Chapters = 6;

    // The chapter at whose start the book "modernizes" (the Rebinding): scribe.moved (v1) retires and
    // scribe.moved.v2 (adds facing) becomes the written shape. Old chapters keep folding, upcast at read.
    internal const int RebindingChapter = 4;

    // The Echo replays the player's action from this many turns ago. A constant — its ramp is spatial.
    internal const int Lag = 12;

    // The second Echo's offset, which unlike the Echo's does tighten: 24 on the first page, two fewer on each
    // descent, never below 14 — so 24, 22, 20, 18, 16, 14 across the six chapters, reaching the floor exactly on
    // the last one. It is deliberately FAR further back than the Echo at the start (twice the lag) so the two
    // pursuers are never the same threat: one is your recent past, the other is who you were long ago.
    internal const int FarLagStart = 24;
    internal const int FarLagStep = 2;
    internal const int FarLagFloor = 14;

    // The offset for a chapter. Clamped at both ends: chapter 0 or less cannot occur, and the floor is the point
    // past which the shadow would crowd the Echo rather than threaten separately.
    internal static int FarLag(int chapter) =>
        Math.Max(FarLagFloor, FarLagStart - (FarLagStep * (Math.Max(1, chapter) - 1)));

    // When the player springs a snare, the Echo stalls in an ink-blot for this many turns (the paradox cursor
    // holds: the stalled action replays after the stall — snares buy time, they never delete history).
    internal const int SnareStallTurns = 3;

    // When you shred the chapter the Echo is still replaying, it loses your trail and wanders your current floor,
    // blind, for this many turns before it re-locks onto your path — the cursor is frozen the whole time, so it
    // resumes far behind. Long enough to feel like real breathing room; the ink you forfeit is the price.
    internal const int ShredLostTurns = 10;

    // Player-chosen names are sanitized and capped to this length before they are ever logged or drawn.
    internal const int MaxScribeNameLength = 24;

    // The name a scribe gets when none is given (or the given one sanitizes to nothing). It is logged in
    // run.started, so the goldens pin it.
    internal const string DefaultScribeName = "Scribe";

    // How many full-page regeneration attempts the Bookbinder makes before giving up (each attempt is a fresh
    // DeriveChild seed). Generous: a valid page is found almost immediately, so this is a safety ceiling.
    internal const int MaxGenerationAttempts = 96;

    // Chamber count range (open rectangular rooms stamped before the maze is carved).
    internal const int MinChambers = 2;
    internal const int MaxChambers = 3;

    // Ink economy. Ink is a score, never spent: each Margin Lens lights by itself once the ink total reaches its
    // threshold (TurnEngine.MaybeUnlockLenses).
    internal const int CartographerLensThreshold = 15;
    internal const int HabitLensThreshold = 10;
    internal const int InkPerCache = 5;

    // The odd-cell grid dimensions for a chapter — modestly larger later, capped to stay terminal-friendly.
    // Both are ODD (a room-cell maze needs odd dimensions: room cells at odd coordinates, walls between).
    internal static int GridWidth(int chapter) => Math.Min(31 + ((chapter - 1) * 2), 41);

    internal static int GridHeight(int chapter) => Math.Min(21 + ((chapter - 1) * 2), 25);

    // Fraction of dead-ends knocked through when braiding: high early (loopy, forgiving), low late (mazier,
    // tense). Loops are what turn a tree into a chase arena, so even the last chapter keeps some.
    internal static double BraidFactor(int chapter) => Math.Max(0.30, 0.75 - ((chapter - 1) * 0.09));

    // How many plate/gate pairs seal the path to the stairs (in series with the one locked door). Ramps up so
    // later chapters demand more choreography; every chapter has at least one (chapter VI's guaranteed beat).
    internal static int GatesInChapter(int chapter) => Math.Clamp((chapter + 1) / 2, 1, 3);

    // How many ink caches to scatter in the reachable outer maze (more ink later, to afford lenses).
    internal static int InkCaches(int chapter) => 3 + chapter;
}
