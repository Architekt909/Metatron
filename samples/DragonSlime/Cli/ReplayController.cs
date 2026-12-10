namespace DragonSlime.Cli;

/*
  ReplayController — the playback state machine for `replay`, deliberately pure (no Console, no timers) so it
  can be hammered by tests with adversarial, accidental, and expected input. The actual key reading and
  sleeping live in ReplayCommand; everything that decides "where are we, are we paused, how fast" lives here.

  Invariants it always upholds, no matter what keys arrive (cat-on-keyboard included):
    * Cursor stays within [0, turnCount - 1].
    * IntervalMs stays within [MinIntervalMs, MaxIntervalMs].
    * Unknown keys are ignored (never throw, never move anything).

  Speed bounds: the fastest is 10 turns/second (100ms) and the slowest is 1 turn / 10 seconds (10,000ms).
  Up/Down change speed multiplicatively so the whole range is a few presses apart, and both ends clamp hard.
*/
internal sealed class ReplayController
{
    internal const int MinIntervalMs = 100;     // fastest: 10 turns / second
    internal const int MaxIntervalMs = 10_000;  // slowest: 1 turn / 10 seconds
    internal const int DefaultIntervalMs = 700;

    private readonly int _turnCount;

    internal ReplayController(int turnCount, bool startPaused)
    {
        _turnCount = Math.Max(1, turnCount); // at least one turn so the cursor range is valid
        Paused = startPaused;
        IntervalMs = DefaultIntervalMs;
        Cursor = 0;
    }

    internal int Cursor { get; private set; }

    internal bool Paused { get; private set; }

    internal int IntervalMs { get; private set; }

    // Apply one key. Returns true iff the user asked to quit. Bounds are enforced unconditionally; any key
    // we don't recognize is simply ignored.
    internal bool Handle(ConsoleKey key)
    {
        switch (key)
        {
            case ConsoleKey.Q:
            case ConsoleKey.Escape:
                return true;
            case ConsoleKey.Spacebar:
                Paused = !Paused;
                break;
            case ConsoleKey.LeftArrow: // rewind a turn (auto-pauses to let you read it)
                Cursor = Math.Max(0, Cursor - 1);
                Paused = true;
                break;
            case ConsoleKey.RightArrow: // fast-forward a turn (auto-pauses)
                Cursor = Math.Min(_turnCount - 1, Cursor + 1);
                Paused = true;
                break;
            case ConsoleKey.UpArrow: // faster (smaller interval)
                IntervalMs = Math.Clamp(IntervalMs * 2 / 3, MinIntervalMs, MaxIntervalMs);
                break;
            case ConsoleKey.DownArrow: // slower (larger interval)
                IntervalMs = Math.Clamp(IntervalMs * 3 / 2, MinIntervalMs, MaxIntervalMs);
                break;
            default:
                break; // ignored
        }

        return false;
    }

    // Auto-advance one turn while playing. Returns false (and pauses on the final frame) at the end.
    internal bool Advance()
    {
        if (Cursor >= _turnCount - 1)
        {
            Paused = true;
            return false;
        }

        Cursor++;
        return true;
    }
}
