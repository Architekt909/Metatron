using System.Globalization;
using InkAndEcho.Composition;
using MetatronGameKit.Cli;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Cli;

/*
  `demo` — a watchable, deterministic attract run for a cold-open player: auto-play a golden seed at a readable
  pace, then clean up. No manual, no controls needed — just watch the Echo hunt the Scribe through a full arc
  (seed 8 is short and ends in a catch, so it tells the whole story in well under a minute). It regenerates
  from the seed into a throwaway temp file — nothing is committed, and it never touches the player's own save.
  Press any key to skip (the play loop's --auto path watches for a keystroke).

  `demo --rite` shows the other ending: the Rite of Revocation, which destroys the key of every chapter scope and
  leaves every copy — the save, the vault, any backup — dark forever. It is the sample's most convincing
  demonstration, and without this verb it is reachable only by playing the whole book by hand.

  Why it runs at full speed, which is a measurement and not a preference. The Rite is only offered at the final
  page, and across seeds 1–200 there is no short way there: the shortest seed reaching chapter 6 is 179 at
  578 turns and it ends caught (so it is never offered the ending at all); the shortest that reaches the final page
  is 189 at 720 turns. At the demo's readable 160 ms that is two minutes of watching. So the rite run plays the
  whole campaign at zero delay — a real 720-turn book written to a real encrypted store, flickering past — and
  arrives at the ending in seconds. Seed 189 also tears out chapter 1 on the way, so the Rite lands on a campaign
  that has already lost a page.
*/
internal static class DemoCommand
{
    internal static async Task<int> RunAsync(CommandLine cmd)
    {
        var profile = InkAndEchoCli.ResolveProfile(cmd);
        var rite = cmd.HasSwitch("--rite");
        var db = Path.Combine(Path.GetTempPath(), string.Create(CultureInfo.InvariantCulture, $"inkandecho-demo-{Environment.ProcessId}.db"));
        Cleanup(db);

        if (!profile.Quiet)
        {
            // Only a terminal is cleared: into a file or a pipe the escape code would be stray bytes at the top.
            if (profile.ClearScreen)
                Console.Write(Ansi.ClearScreen);
            Console.WriteLine(Ansi.Paint(
                rite
                    ? "  DEMO: a whole book at full speed, ending in the Rite.  Press any key to skip."
                    : "  DEMO: watch the Echo hunt the Scribe.  Press any key to skip.",
                AnsiColor.BrightCyan,
                profile.UseColor));
            Console.WriteLine();
        }

        try
        {
            var args = PlayArgs(cmd, db);
            return await PlayCommand.RunAsync(new CommandLine([.. args], InkAndEchoCli.ValueFlags)).ConfigureAwait(false);
        }
        finally
        {
            Cleanup(db);
        }
    }

    // What `demo` asks `play` for. A function, not an inline list, so a test can read the request this verb makes
    // (the seed and the pace together), which is what matters, rather than the seed constants alone.
    internal static IReadOnlyList<string> PlayArgs(CommandLine cmd, string db)
    {
        ArgumentNullException.ThrowIfNull(cmd);

        // The rite run pins its own seed and its own pace; see the header for the measurement behind both.
        var rite = cmd.HasSwitch("--rite");
        var seed = rite ? RiteSeed : AttractSeed;
        var delay = cmd.Value("--delay") ?? (rite ? RiteDelayMs : AttractDelayMs).ToString(CultureInfo.InvariantCulture);
        var args = new List<string>
        {
            "play", db, "--auto",
            "--seed", seed.ToString(CultureInfo.InvariantCulture),
            "--delay", delay,
        };
        if (rite)
            args.Add("--rite");
        if (cmd.HasSwitch("--quiet"))
            args.Add("--quiet");
        if (cmd.HasSwitch("--no-color"))
            args.Add("--no-color");
        if (cmd.HasSwitch("--force-color"))
            args.Add("--force-color");
        if (cmd.HasSwitch("--debug"))
            args.Add("--debug"); // forwarded like the rest, so `demo --debug` shows what `play --debug` shows
        return args;
    }

    // The two attract seeds, named so a test can assert them rather than a comment claiming them. Both are
    // constants on purpose: a seed a runtime search picks is not stable, and an attract mode that silently
    // becomes a different story is worse than none.
    internal const ulong AttractSeed = 8;    // 40 turns, ends in a catch - the whole arc in under a minute
    internal const ulong RiteSeed = 189;     // 720 turns, reaches the final page, tears out chapter 1 on the way

    // The two paces, per turn: readable for the attract run, full speed for the rite run (see the header).
    private const int AttractDelayMs = 160;
    private const int RiteDelayMs = 0;

    // Remove the throwaway demo save and its sibling vault/keystore folders.
    private static void Cleanup(string db)
    {
        StoreComposition.DeleteDatabaseFiles(db);
        StoreComposition.DeleteVault(db);
        StoreComposition.DeleteKeyDirectory(db);
    }
}
