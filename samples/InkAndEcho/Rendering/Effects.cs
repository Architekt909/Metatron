using InkAndEcho.Bookbinder;
using InkAndEcho.Projection;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Rendering;

/*
  Effects — the "juice": short, render-only beats that make a cold-open player notice the important moments
  (where you are, when the Echo wakes, when a paradox or a shred happens). They never touch the event log, so
  determinism and the goldens are unaffected. Each gates differently, stated on the method:
  the launch pulse needs colour, and a revealed beat line is suppressed only by --quiet.
*/
internal static class Effects
{
    // The pulse's frame count: ten toggles of the scribe's colour, at the caller's tick (half a second in play).
    private const int PulseFrames = 10;

    // The @ pulses a few times at launch so the eye locks onto you — the first cold-open problem is "where am I?".
    // A no-op without colour (--quiet, --no-color, a pipe), because the blink is a colour change.
    internal static async Task LaunchPulseAsync(TextWriter output, Page page, CampaignState state, TerminalProfile profile, Func<Task> delay, Func<bool> abort, string? bar = null)
    {
        if (!profile.UseColor)
            return; // no colour (quiet / pipe) → no pulse

        output.Write(Ansi.ClearScreen);

        // Blink the scribe for ~5 seconds at a half-second rate, so it is impossible to miss where you are — but
        // any key skips straight into the game (FrameAnimator aborts on a keypress).
        var frames = new List<string>();
        for (var i = 0; i < PulseFrames; i++)
            frames.Add(PageRenderer.Compose(page, state, profile, i % 2 == 0 ? AnsiColor.BrightWhite : AnsiColor.BrightGreen, bar));

        await FrameAnimator.PlayAsync(output, frames, enabled: true, delay, abort).ConfigureAwait(false);
    }

    // A beat lands: speak one line so the player registers it (the Echo waking, a paradox, a shred, a descent,
    // the ending), then wait to be dismissed — a human presses a key (we tell them "(press any key)"); a demo
    // self-advances on a timer; a pipe does not wait. Drawn below the current frame; the next turn's screen-clear
    // wipes it. Suppressed only by --quiet: a pipe or --auto without --quiet still prints the line.
    internal static async Task RevealAsync(TextWriter output, string line, TerminalProfile profile, Func<Task> dismiss, bool waitForKey)
    {
        if (profile.Quiet)
            return;

        output.WriteLine();
        output.WriteLine(Ansi.Paint("  " + line + (waitForKey ? "   (press any key)" : string.Empty), AnsiColor.BrightWhite, profile.UseColor));
        await dismiss().ConfigureAwait(false);
    }
}
