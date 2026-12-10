namespace MetatronGameKit.Terminal;

/*
  FrameAnimator — the one animation primitive a game shares through the kit. It plays a short sequence of pre-rendered
  ASCII frames to the terminal, a `delay` apart, flicker-free (it redraws from Home instead of clearing), and a
  keypress can cut it short. Every "effect" — a pulse, a screen flash, an ink-blot bloom, a reveal — is just "a
  few frames", so there are no bespoke animation loops, no timers, and no dependency: the whole vocabulary is
  frame-builders + this player.

  The invariant that keeps effects safe: when `enabled` is false (a --quiet / scripted / --auto golden-capture
  run, or effects turned off) this is a complete no-op. Effects are frosting on the render; they never touch the
  event log, so determinism, the goldens, and CI are never affected by them.
*/
internal static class FrameAnimator
{
    // Play `frames` in order. `delay` runs between frames (inject Task.Delay in play; a completed task in tests).
    // `abort` (optional) lets a keypress end the animation early. No-op when disabled or there are no frames.
    internal static async Task PlayAsync(
        TextWriter output,
        IReadOnlyList<string> frames,
        bool enabled,
        Func<Task> delay,
        Func<bool>? abort = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(delay);

        if (!enabled || frames.Count == 0)
            return;

        output.Write(Ansi.HideCursor);
        try
        {
            for (var i = 0; i < frames.Count; i++)
            {
                output.Write(Ansi.Home);
                output.Write(frames[i]);
                if (abort?.Invoke() == true)
                    break;
                if (i < frames.Count - 1)
                    await delay().ConfigureAwait(false);
            }
        }
        finally
        {
            output.Write(Ansi.ShowCursor);
        }
    }
}
