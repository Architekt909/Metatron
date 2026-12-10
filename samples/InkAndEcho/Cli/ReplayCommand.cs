using System.Diagnostics;
using System.Globalization;
using InkAndEcho.Composition;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Rendering;
using InkAndEcho.Verification;
using Metatron.Projections;
using MetatronGameKit.Cli;
using MetatronGameKit.Composition;
using MetatronGameKit.Terminal;
using MetatronGameKit.Verification;

namespace InkAndEcho.Cli;

/*
  `replay <db>` — watch a recorded session play back, frame by frame, each frame an exact render of an exactly
  reconstructed past state.

  Each frame is the turn as the player saw it end: the frame is folded to the turn's last event, after the Echo
  has replied (Verification/FrameBoundaries.cs is the single definition of a frame, and the tests that assert
  against it call the same method). The head lines up too: `chapter.entered` carries turn 0, so frame 1 is the
  board as it stood before the player moved — the same board the live loop draws before it accepts a key. What
  differs is the tail: replay renders one frame more than a player saw, the state after the final turn, which the
  live loop never draws because the run ended on it.

  There is no RNG here and no engine: each frame is a RebuildEphemeral of the campaign state at a past sequence,
  rendered through the same PageRenderer play uses. This is the record→replay killer feature: the save you loaded
  IS the debugger. Interactive stepping (any key advances, q quits) unless output/stdin is redirected, in which
  case it plays straight through (scriptable for CI).
*/
internal static class ReplayCommand
{
    internal static int Run(CommandLine cmd)
    {
        var db = cmd.Positionals.Count > 0 ? cmd.Positionals[0] : InkAndEchoCli.DefaultBookPath;
        var profile = InkAndEchoCli.ResolveProfile(cmd);

        var keystore = KeystoreSelector.Select(db);
        using var store = StoreComposition.Open(db, keystore.Provider, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());

        var oath = OathSpeaker.Speak(store, profile);
        if (!oath.Intact)
            return ExitCodes.Divergence; // "This is not the book you wrote."

        // One read of the log (a read decrypts every payload), used both to select frames and to count events.
        var log = store.ReadFrom(0);

        // One frame per turn, folded to the turn's last event so the Echo has already replied. The rule and the
        // four cases it turns on live in FrameBoundaries; this call site deliberately holds none of it, because
        // the two tests that assert against this selection call the same method.
        var frames = FrameBoundaries.Of(log, EventRegistry.PostRebinding());

        // Cold on purpose: never pass the snapshot store here (ADR-0090). This verb's whole claim is that each frame
        // is rebuilt from the log alone, the printed line says nothing is cached, and a test asserts that wording. A
        // snapshot here would make all three false to save milliseconds nobody is waiting for.
        var replayer = new Replayer(store);
        var view = new ReplayView();
        var input = profile.Quiet || Console.IsInputRedirected ? null : InputSource.ForConsole();

        // The one number. It counts frames rebuilt and times only the folds, which is the sole honest shape here:
        // frames are a subset of events (one per player turn), each frame re-folds the whole log from sequence 0,
        // the walk can quit early on 'q', and an interactive walk blocks on a keypress between frames — so "events
        // in X ms" measured around the walk would be wrong twice over and would mostly measure human reading time.
        var rebuiltFrames = 0;
        var foldTicks = 0L;
        var eventCount = log.Count;

        ReplayDebugger.Walk(
            frames,
            renderAt: sequence =>
            {
                if (profile.Quiet)
                    return;
                var startedAt = Stopwatch.GetTimestamp();
                var state = replayer.RebuildEphemeral(() => new CampaignState(EventRegistry.PostRebinding()), sequence);
                foldTicks += Stopwatch.GetTimestamp() - startedAt;
                rebuiltFrames++;
                PageRenderer.Render(Console.Out, view.PageFor(state), state, profile);
            },
            input,
            Console.Out,
            $"The record ends. Replay it again with: dotnet run --project samples/InkAndEcho -- replay \"{db}\"");

        // Non-quiet only: --quiet output is what the goldens and the parity oracle compare byte-for-byte, and a
        // wall-clock figure inside a compared artifact is a permanent flake.
        if (!profile.Quiet)
        {
            var foldMs = foldTicks * 1000.0 / Stopwatch.Frequency;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"rebuilt {rebuiltFrames} frames from {eventCount} events in {foldMs:F0} ms: every frame folded from the log, nothing cached."));
        }

        return ExitCodes.Ok;
    }
}
