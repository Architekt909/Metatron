using System.Globalization;
using DragonSlime.Composition;
using DragonSlime.Events;
using DragonSlime.Rendering;
using Metatron;
using Metatron.Sqlite;

namespace DragonSlime.Cli;

/*
  `replay <db>` — a movie of a saved session, driven entirely by the LOG (no RNG). The same TurnView renders
  it; only the input source differs (the event log instead of the keyboard), which is the whole point: a
  replay can't diverge because it isn't re-deciding anything, just re-reading.

  Scrubbing — the best Metatron demo in the sample — is powered by re-folding the log to an earlier sequence
  (time-travel). The playback state machine and its bounds live in ReplayController (pure + tested); this
  file just reads keys and sleeps. With stdin redirected (a pipe), it renders every frame in order and exits.

  A kill turn's beat (ReplayPlayer.BeatAt) shows before the turn's own frame, with an empty footer. Piped, it prints with
  no wait. Auto-play shows it for BeatMs of the turn's interval and the frame for the rest, so a turn still takes one
  interval. Stepping and rewinding show turn frames only.
*/
internal static class ReplayCommand
{
    private const int PollMs = 40;

    internal static int Run(CommandLine cmd)
    {
        if (cmd.Positionals.Count < 1)
            throw new UsageException("replay needs: replay <db>");

        var dbPath = cmd.Positionals[0];
        if (!File.Exists(dbPath))
        {
            Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture, $"No database at '{dbPath}'."));
            return ExitCodes.Failure;
        }

        IReadOnlyList<EventEnvelope> events;
        using (var store = StoreComposition.Open(dbPath, new SystemClock(), new GuidIdGenerator()))
            events = store.ReadFrom(0);

        if (events.Count == 0 || events[0].Kind != GameEventKind.GameStarted)
        {
            Console.Error.WriteLine("That database is empty or not a DragonSlime session.");
            return ExitCodes.Failure;
        }

        var player = new ReplayPlayer(events);
        var color = DragonSlimeCli.UseColor(cmd);

        return Console.IsInputRedirected
            ? PlayBackNonInteractive(player, color)
            : PlayBackInteractive(player, color, startPaused: cmd.HasSwitch("--step"));
    }

    // Redirected stdin (a pipe / CI): render every frame in order, append-style, each kill turn's beat before its frame,
    // and exit.
    private static int PlayBackNonInteractive(ReplayPlayer player, bool color)
    {
        var options = new RenderOptions(color, ClearScreen: false);
        for (var turn = 0; turn < player.TurnCount; turn++)
        {
            if (player.BeatAt(turn) is { } beat)
                KillScreen.Render(Console.Out, beat, string.Empty, options);
            Render(player, turn, paused: false, ReplayController.DefaultIntervalMs, options);
        }

        return ExitCodes.Ok;
    }

    private static int PlayBackInteractive(ReplayPlayer player, bool color, bool startPaused)
    {
        var options = new RenderOptions(color, ClearScreen: true);
        var control = new ReplayController(player.TurnCount, startPaused);

        Console.Write(Ansi.HideCursor);
        try
        {
            RenderCurrent(player, control, options);

            // The part of the current turn's interval its beat already took, so the frame takes the rest.
            var beatTookMs = 0;
            while (true)
            {
                if (control.Paused)
                {
                    beatTookMs = 0;
                    if (control.Handle(Console.ReadKey(intercept: true).Key))
                        break;
                }
                else if (KeyArrivesWithin(control.IntervalMs - beatTookMs))
                {
                    beatTookMs = 0;
                    if (control.Handle(Console.ReadKey(intercept: true).Key))
                        break;
                }
                else
                {
                    // No key in the turn's interval: advance a turn. A kill turn shows its beat first, for BeatMs.
                    beatTookMs = 0;
                    if (control.Advance() && player.BeatAt(control.Cursor) is { } beat)
                    {
                        var beatTurn = control.Cursor;
                        KillScreen.Render(Console.Out, beat, string.Empty, options);
                        var beatMs = BeatMs(control.IntervalMs);
                        if (!KeyArrivesWithin(beatMs))
                        {
                            beatTookMs = beatMs;
                        }
                        else
                        {
                            if (control.Handle(Console.ReadKey(intercept: true).Key))
                                break;

                            // A pause on the beat keeps the beat on screen; the turn's frame comes when play resumes.
                            if (control.Paused && control.Cursor == beatTurn)
                            {
                                KillScreen.Render(Console.Out, beat, Footer(beatTurn, player.TurnCount, paused: true, control.IntervalMs), options);
                                continue;
                            }
                        }
                    }
                }

                RenderCurrent(player, control, options);
            }
        }
        finally
        {
            Console.Write(Ansi.ShowCursor);
        }

        return ExitCodes.Ok;
    }

    // A kill turn's beat takes this part of the turn's interval in auto-play; the turn's frame takes the rest.
    internal static int BeatMs(int intervalMs) => intervalMs / 2;

    // Polls the console every PollMs, the last sleep cut to what is left, for up to ms; true as soon as a key is waiting.
    private static bool KeyArrivesWithin(int ms)
    {
        for (var waited = 0; waited < ms && !Console.KeyAvailable;)
        {
            var step = Math.Min(PollMs, ms - waited);
            Thread.Sleep(step);
            waited += step;
        }

        return Console.KeyAvailable;
    }

    private static void RenderCurrent(ReplayPlayer player, ReplayController control, RenderOptions options) =>
        Render(player, control.Cursor, control.Paused, control.IntervalMs, options);

    private static void Render(ReplayPlayer player, int cursor, bool paused, int intervalMs, RenderOptions options) =>
        TurnView.Render(Console.Out, player.StateAt(cursor), player.NarrationAt(cursor), player.FaceAt(cursor), Footer(cursor, player.TurnCount, paused, intervalMs), options);

    // The replay's position, play state, controls and speed.
    internal static string Footer(int cursor, int turnCount, bool paused, int intervalMs) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"replay {cursor + 1}/{turnCount} {(paused ? "PAUSED" : "playing")}  Space pause  <-/-> step  Up/Dn speed {intervalMs}ms  Q quit");
}
