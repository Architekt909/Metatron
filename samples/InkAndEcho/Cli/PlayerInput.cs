using InkAndEcho.Bookbinder;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using MetatronGameKit.Cli;

namespace InkAndEcho.Cli;

// What a keystroke resolves to. Three outcomes, not two: an action to commit (Act), a quit (Quit), or an
// illegal/no-op keystroke that must cost nothing (Blocked) — bumping a wall or pressing an invalid key does not
// spend a turn, so it can never advance the Echo. (Answering an illegal key with Wait would quietly burn a turn
// against a lagged pursuer.)
internal enum InputOutcomeKind
{
    Act,
    Quit,
    Blocked,
}

// Why a step was rejected — so the loop can speak a one-line hint after a repeated bump (a
// player who bumps the same obstacle twice is confused and deserves a word). None = a rejection with nothing
// worth explaining (an unrecognized key, or a context-less no-op like shred on chapter 1).
internal enum BlockReason
{
    None,
    Wall,           // a wall or the edge of the page
    LockedDoor,     // a shut door and you do not hold its key
    SealedGate,     // a shut gate whose plate is unpressed
    NothingToShred, // pressed shred with no finished chapter yet (you are still on the first page)
    AlreadyShredded, // pressed shred, but the last finished chapter is already torn out
}

internal readonly record struct InputOutcome(InputOutcomeKind Kind, PlayerAction Action, BlockReason Reason)
{
    internal static InputOutcome Act(PlayerAction action) => new(InputOutcomeKind.Act, action, BlockReason.None);

    internal static InputOutcome Quit { get; } = new(InputOutcomeKind.Quit, default, BlockReason.None);

    internal static InputOutcome Blocked(BlockReason reason) => new(InputOutcomeKind.Blocked, default, reason);
}

/*
  PlayerInput — the pure map from a keystroke to an outcome, given the current fold + page. The whole game is
  now move-only: arrows or hjkl. There are no take/unlock/press/descend keys — a step onto a key, a door, a
  plate, or the stairs does the thing (PlayerAction.Step; TurnEngine.BuildStep). The only non-movement inputs
  are wait (space), shred (s), the ending choice at the last page (w / r), and quit (q).

  The input layer is where move-legality lives. The engine (TurnEngine) is a permissive log authority — it will
  faithfully log any action, including a walk through a wall — because its contract is "an illegal action costs
  nothing; the caller filters." The three callers each filter at their own layer: the AutoScribe bot filters via
  BFS over open floor; the tests submit raw Moves deliberately (to construct scenarios without pathfinding a
  maze); and here, the human's caller, we reject a step that would leave the walkable floor — and report why,
  so a repeated bump can be explained. That keeps the kernel pure while making the human experience correct.
*/
internal static class PlayerInput
{
    internal static InputOutcome Map(InputKey key, CampaignState state, Page page)
    {
        // Movement — arrows or hjkl. Screen coordinates: north is dy = -1. A walkable step is a Step (which
        // reacts to whatever it lands on); a blocked step names its reason and costs no turn.
        if (DeltaFor(key) is { } d)
        {
            var dest = new Point(state.Scribe.Position.X + d.Dx, state.Scribe.Position.Y + d.Dy);
            var reason = BlockedReasonFor(state, page, dest);
            return reason == BlockReason.None
                ? InputOutcome.Act(PlayerAction.Step(d.Dx, d.Dy))
                : InputOutcome.Blocked(reason);
        }

        switch (char.ToLowerInvariant(key.Char))
        {
            case 'q':
                return InputOutcome.Quit; // the log already holds every turn so far
            case 's':
                // Shred the most-recently-finished chapter (the current chapter minus one), the safe default. On
                // the first page there is nothing finished to shred yet, and a chapter already torn out cannot be
                // torn again — say which (a deliberate press earns a word, and a silent no-op reads as a dead key).
                if (state.Scribe.Chapter <= 1)
                    return InputOutcome.Blocked(BlockReason.NothingToShred);
                return state.Scribe.ShreddedChapters.Contains(state.Scribe.Chapter - 1)
                    ? InputOutcome.Blocked(BlockReason.AlreadyShredded)
                    : InputOutcome.Act(PlayerAction.Shred(state.Scribe.Chapter - 1));
            case 'w':
                return state.FinalPageReached ? InputOutcome.Act(PlayerAction.WalkAway) : InputOutcome.Blocked(BlockReason.None);
            case 'r':
                return state.FinalPageReached ? InputOutcome.Act(PlayerAction.Rite) : InputOutcome.Blocked(BlockReason.None);
            case ' ':
                return InputOutcome.Act(PlayerAction.Wait); // a deliberate wait — a real choice against the lag
            default:
                return InputOutcome.Blocked(BlockReason.None); // an unrecognized key does nothing and costs no turn
        }
    }

    // Can the scribe step onto `dest` right now? Convenience over BlockedReasonFor — internal so the move-legality
    // rule can be unit-tested directly.
    internal static bool IsWalkable(CampaignState state, Page page, Point dest) =>
        BlockedReasonFor(state, page, dest) == BlockReason.None;

    // Why a step onto `dest` is (or is not) legal right now. Floor within the map, AND not a still-closed
    // barrier: a door you cannot yet open (no key), or a gate whose plate is unpressed. A held-key door is
    // Walkable — stepping onto it auto-unlocks it (BuildStep), so it is not a block. Mirrors AutoScribe's
    // closed-barrier rule so the human and the bot agree on legality.
    internal static BlockReason BlockedReasonFor(CampaignState state, Page page, Point dest)
    {
        if (!page.Grid.IsFloor(dest))
            return BlockReason.Wall; // a wall, or off the edge of the map

        if (dest == page.Lock.DoorTile && !state.Board.IsDoorOpen(page.Lock.Id))
            return state.Scribe.HoldsKey(page.Lock.Id) ? BlockReason.None : BlockReason.LockedDoor;

        foreach (var gate in page.Gates)
        {
            if (dest == gate.GateTile && !state.Board.IsGateOpen(gate.Id))
                return BlockReason.SealedGate;
        }

        return BlockReason.None;
    }

    // Movement: arrow keys, or hjkl (vim) — wasd is not used because w/a/s/d collide with the verb keys
    // (w = walk-away, s = shred).
    private static (int Dx, int Dy)? DeltaFor(InputKey key) => key.Key switch
    {
        ConsoleKey.UpArrow => (0, -1),
        ConsoleKey.RightArrow => (1, 0),
        ConsoleKey.DownArrow => (0, 1),
        ConsoleKey.LeftArrow => (-1, 0),
        _ => char.ToLowerInvariant(key.Char) switch
        {
            'k' => (0, -1),
            'l' => (1, 0),
            'j' => (0, 1),
            'h' => (-1, 0),
            _ => ((int, int)?)null,
        },
    };
}
