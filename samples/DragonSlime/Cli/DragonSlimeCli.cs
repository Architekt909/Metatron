using System.Diagnostics.CodeAnalysis;
using Metatron.Sqlite;

namespace DragonSlime.Cli;

// Process exit codes, kept in one place: 0 success, 1 you-typed-it-wrong, 2 runtime failure, 3 a self-check
// divergence (a real bug was found — distinct from the tool itself failing).
internal static class ExitCodes
{
    internal const int Ok = 0;
    internal const int Usage = 1;
    internal const int Failure = 2;
    internal const int Divergence = 3;
}

/*
  DragonSlimeCli — verb dispatch, usage text, and the top-level exception boundary. The whole program is
  wrapped so that nothing reaches the user as a stack trace: a malformed command is a clean usage error
  (exit 1); a hostile/missing/wrong-key database or any other runtime fault is an actionable message
  (exit 2); --debug re-surfaces the gory details for developers. This is the elegant-errors discipline the
  rest of the sample is built to honor.
*/
internal static class DragonSlimeCli
{
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Top-level CLI boundary: every failure must become a clean message + exit code, never a stack trace. --debug re-surfaces details.")]
    internal static int Run(string[] args)
    {
        // Read directly off argv: CommandLine's own constructor can now raise a UsageException (a value flag
        // with nothing after it), so --debug must be readable before parsing can be trusted to succeed.
        var debug = Array.IndexOf(args, "--debug") >= 0;

        try
        {
            var cmd = new CommandLine(args);
            RejectUnknownFlags(cmd);
            return VerbFor(args, Console.IsInputRedirected) switch
            {
                "play" => PlayCommand.Run(cmd),
                "replay" => ReplayCommand.Run(cmd),
                "selfcheck" => SelfCheckCommand.Run(cmd),
                "inspect" => InspectCommand.Run(cmd),
                "help" or "--help" or "-h" or "" => Usage(ExitCodes.Ok),
                _ => Unknown(cmd.Verb),
            };
        }
        catch (UsageException ex)
        {
            // The one line that says what was wrong, and where the full usage is: printing all of it here buried the
            // actual mistake under twenty lines of text.
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(HelpPointer);
            return ExitCodes.Usage;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Something went wrong: " + ex.Message);
            if (HintFor(ex) is { } hint)
                Console.Error.WriteLine("  " + hint);
            if (debug)
                Console.Error.WriteLine(ex);
            return ExitCodes.Failure;
        }
    }


    // Which flags each verb accepts. Without this table a typo is silently ignored: CommandLine deliberately
    // turns any unrecognised `--token` into a harmless switch (its own comment says so), so `--quite` ran the
    // game noisily, `--setp` replayed at full speed, and `--sead 7` selfchecked from seed 1 — each looking like
    // the tool disobeying rather than the reader mistyping. A flag nobody reads is worse than a rejected one.
    // Kept as a table of what each verb reads, so adding a flag without listing it here fails the moment it is
    // typed — and every entry below is a flag some command actually reads (--debug and --no-color are read by
    // this file, for every verb).
    private static readonly Dictionary<string, string[]> KnownFlagsByVerb = new(StringComparer.Ordinal)
    {
        ["play"] = ["--name", "--quiet", "--no-color", "--debug"],
        ["replay"] = ["--step", "--no-color", "--debug"],
        ["selfcheck"] = ["--count", "--seed", "--out", "--quiet", "--no-color", "--debug"],
        ["inspect"] = ["--no-color", "--debug"],
    };

    // A usage error names the flag AND what the verb does accept, because "unknown option" without the list is a
    // guessing game. Verbs outside the table (help, an unknown verb) are left alone: the dispatch below answers
    // those, and rejecting a flag on a verb that does not exist would bury the real mistake.
    private static void RejectUnknownFlags(CommandLine cmd)
    {
        if (!KnownFlagsByVerb.TryGetValue(cmd.Verb, out var known))
            return;

        foreach (var flag in cmd.Flags)
        {
            if (!known.Contains(flag, StringComparer.Ordinal))
            {
                throw new UsageException(
                    $"'{cmd.Verb}' does not take '{flag}'. It accepts: {string.Join(" ", known)}");
            }
        }
    }

    // Which hint, if any. A hint must match the failure: an unconditional "wrong key" hint is false for a
    // locked file, a full disk, a permissions error or an internal invariant failure, and a wrong hint is
    // worse than none — it sends the reader hunting a key problem that does not exist. This is a bug fix, not
    // the refactor ADR-0080 freezes: DragonSlime keeps its own self-contained code and does not move onto the
    // shared kit.
    internal static string? HintFor(Exception ex) => ex switch
    {
        // The open failures a consumer acts on arrive as one StoreOpenException whose Failure names the cause, so the
        // hint matches the cause rather than a message or a SQLite result code.
        StoreOpenException { Failure: StoreOpenFailure.NotADatabaseOrWrongKey } =>
            "the save may not be a DragonSlime database, or it may be encrypted with a different key.",
        StoreOpenException { Failure: StoreOpenFailure.CannotOpen } =>
            "the save could not be opened at that path: check the name, and that a folder is not sitting where the file should be.",
        FileNotFoundException or DirectoryNotFoundException => "no save at that path: play one first, or check the name.",
        UnauthorizedAccessException => "no permission to read or write there.",
        IOException => "the file could not be read or written: another program may hold it, or the disk may be full.",
        _ => null, // an unexpected fault: the message above is all that is honestly known
    };

    // Color is on only when it's wanted AND useful: not suppressed by --no-color, not piped/redirected, and
    // the NO_COLOR convention is respected.
    internal static bool UseColor(CommandLine cmd) =>
        !cmd.HasSwitch("--no-color")
        && !Console.IsOutputRedirected
        && Environment.GetEnvironmentVariable("NO_COLOR") is null;

    private static int Unknown(string verb)
    {
        Console.Error.WriteLine($"Unknown command '{verb}'.");
        Console.Error.WriteLine(HelpPointer);
        return ExitCodes.Usage;
    }

    private const string HelpPointer = "Run with --help to see every command and option.";

    // The verb a run takes: its first argument, or for a run with no arguments, play at a terminal and the usage
    // with redirected input.
    internal static string VerbFor(IReadOnlyList<string> args, bool inputRedirected) =>
        args.Count > 0 ? args[0] : inputRedirected ? string.Empty : "play";

    private static int Usage(int exitCode)
    {
        Console.WriteLine(UsageText);
        return exitCode;
    }

    private const string UsageText =
        """
        Slime & Sequence (dragon-slime) - a Metatron event-sourcing sample.

        USAGE:
          (no verb)
              At a terminal, the same as play: starts the default save, or resumes it while its hero lives.

          play [db] [--name NAME] [--quiet] [--no-color]
              Play interactively against an encrypted SQLite log. The log IS the save:
              quit and relaunch the same db to resume exactly where you left off.

          replay <db> [--step] [--no-color]
              Watch a saved session play back from its log (no RNG; outcomes come from
              the events). Controls: Space pause/resume, <-/-> step a turn (rewind/fast-
              forward), Up/Dn speed, Q quit. --step waits for a key each turn.

          selfcheck --count N --seed S [--out DIR] [--quiet]
              Headless verification over N seeds from S: P1 fold parity + P2 seed
              determinism + encrypted-store persistence. Exits 3 with the failing seeds
              (and NDJSON traces to --out) on any divergence.

          inspect <db> <sequence>
              Time-travel: print the exact game state as of a past sequence number.

        Add --debug to any command for full error detail.
        """;
}
