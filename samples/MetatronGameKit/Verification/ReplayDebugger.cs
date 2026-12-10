using MetatronGameKit.Cli;

namespace MetatronGameKit.Verification;

/*
  ReplayDebugger — the game-agnostic scaffold for the single highest-value feature a game dev gets from an
  event-sourced save: record a real session, then replay it and watch each turn rebuilt from the log, frame by
  frame, to debug an otherwise-untouchable bug. Because the log is the truth, the "debugger" and the save are
  the same object.

  The kit owns only the game-agnostic parts: iterating the frame boundaries and driving the step/quit loop. The
  per-game bits — which sequences are frames, and how to reconstruct + render the state at a sequence
  (RebuildEphemeral through the game's own renderer) — are injected, so any game can share this
  without the kit knowing its fiction. When a run diverges, dumping the seed + trace lets you replay
  the exact failing session — feature and test are the same mechanism.
*/
internal static class ReplayDebugger
{
    // Walk a recorded run frame by frame. `frames` are the boundary sequences (one per turn, chosen by the game —
    // this walker never decides what a frame is); `renderAt(seq)` rebuilds the game's state at that sequence
    // (RebuildEphemeral — an exact fold to that point) and draws it. With an `input` source it steps on each
    // keypress ('q' quits); without one it plays straight through (scripted / non-interactive).
    internal static void Walk(IReadOnlyList<long> frames, Action<long> renderAt, IInputSource? input, TextWriter output, string epilogue)
    {
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(renderAt);
        ArgumentNullException.ThrowIfNull(output);

        foreach (var sequence in frames)
        {
            renderAt(sequence);
            if (input is null)
                continue;
            var key = input.Next();
            if (key is null || char.ToLowerInvariant(key.Value.Char) == 'q')
                break; // quit — the record is unchanged; you can always replay it again
        }

        output.WriteLine(epilogue);
    }
}
