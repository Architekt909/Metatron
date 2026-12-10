using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using InkAndEcho.Rendering;
using Metatron.Projections;
using Metatron.Sqlite;
using MetatronGameKit.Cli;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Cli;

/*
  InkAndEchoCli — verb dispatch, usage, and the top-level exception boundary. The whole program is wrapped so
  nothing reaches the player as a stack trace. A malformed command — a flag this verb does not read, a value flag
  missing its value, or a single-dash token — is a clean usage error (exit 1). A runtime fault becomes a message
  plus exit 2, and a hint only when one is true of that fault: a missing book, a file that is not a book, a wrong
  key, a torn vault, a truncated history and a permissions or disk failure each get their own, and an unexpected
  fault gets none rather than a guess. An integrity divergence is exit 3, matching `metatron verify`. --debug
  re-surfaces the gory details for developers, and also prints the versions behind a paradox while playing. This
  is the elegant-errors discipline the rest of the sample is built to honor.
*/
internal static class InkAndEchoCli
{
    // The book a verb opens when no path is given.
    internal const string DefaultBookPath = "mybook.db";

    // The value flags across every verb. The kit's parser turns anything else after "--" into a boolean switch,
    // which is why the strict check below exists: without it a typo parses as a switch nobody reads, so
    // `play book.db --vualt` would run happily, do nothing the player asked for, and read as if an out-of-tree
    // vault flag were supported. Frozen: it is shared by every CommandLine the game builds.
    internal static readonly IReadOnlySet<string> ValueFlags =
        new[] { "--seed", "--count", "--out", "--name", "--delay" }.ToFrozenSet(StringComparer.Ordinal);

    // What each verb actually reads. Per-verb, not one global list, because a global list would still accept
    // `inspect --auto` — a flag that does nothing on that verb, which is the same defect one level down. Every
    // boolean here is read somewhere: --auto (PlayCommand), --quiet / --no-color / --force-color (ResolveProfile),
    // --debug (the boundary below and PlayCommand's mechanism line).
    private static readonly Dictionary<string, string[]> KnownFlagsByVerb = new(StringComparer.Ordinal)
    {
        ["play"] = ["--name", "--seed", "--auto", "--rite", "--delay", "--quiet", "--no-color", "--force-color", "--debug"],
        ["demo"] = ["--rite", "--delay", "--quiet", "--no-color", "--force-color", "--debug"],
        ["replay"] = ["--quiet", "--no-color", "--force-color", "--debug"],
        ["inspect"] = ["--quiet", "--no-color", "--force-color", "--debug"],
        // No --quiet here on purpose: SelfCheckCommand never reads it (it has no HasSwitch call at all), and
        // allow-listing a flag a verb ignores is the exact defect this check exists to remove.
        ["selfcheck"] = ["--count", "--seed", "--out", "--debug"],
    };

    // Refuse a flag this verb does not read, or a value flag with no value, as a clean usage error. Called inside
    // Run's try/catch on purpose: the CommandLine constructor runs before that try, so validating in the parser
    // would let the exception escape the boundary as a raw stack trace — the one thing this file's header promises
    // never happens. Reads the raw arguments rather than the parsed line, because the kit's parser keeps no record
    // of what it discarded: an unknown "--x" is indistinguishable from a switch a verb chose not to read, a value
    // flag with nothing after it has become such a switch, and a single-dash "-x" has already become a positional.
    private static void RejectUnknownFlags(string[] args, string verb)
    {
        if (!KnownFlagsByVerb.TryGetValue(verb, out var known))
            return; // a verb with no flag contract (help, or an unknown verb already reported by Unknown)

        for (var i = 1; i < args.Length; i++)
        {
            var token = args[i];
            var isValueFlag = ValueFlags.Contains(token);

            if (token.Length < 2 || token[0] != '-')
                continue; // a positional: a database path, a sequence number

            // The allow-list is checked first, and a value flag is not exempt from it: `inspect book.db --seed 3`
            // and `replay book.db --name x` are refused like any other flag the verb does not read.
            if (!token.StartsWith("--", StringComparison.Ordinal))
                throw new UsageException($"'{token}' is not a flag: flags start with '--'. Run 'help' to see what {verb} accepts.");
            if (!known.Contains(token, StringComparer.Ordinal))
                throw new UsageException($"'{token}' is not a flag {verb} accepts. Run 'help' to see the ones it does.");

            if (!isValueFlag)
                continue;

            // A value flag as the last word has lost its value. The kit's parser would turn it into a switch that
            // no verb reads, so the command would run on the flag's default and never say so.
            if (i + 1 >= args.Length)
                throw new UsageException($"'{token}' requires a value. Run 'help' to see what {verb} accepts.");
            i++; // the value is next and may legitimately look like anything, including "-5"
        }
    }

    // The one place the color flags are read, so play/replay/inspect/demo cannot drift apart on either the
    // contradiction check or the precedence. Rejecting the contradictory pairs here (rather than inventing a
    // winner inside TerminalProfile) is what keeps that type a pure, total function of its inputs.
    internal static TerminalProfile ResolveProfile(CommandLine cmd)
    {
        ArgumentNullException.ThrowIfNull(cmd);

        cmd.RejectConflict(
            "--force-color",
            "--no-color",
            "--force-color keeps color on through a pipe; --no-color removes it everywhere. Pick one.");
        cmd.RejectConflict(
            "--force-color",
            "--quiet",
            "--quiet prints plain, stable text on purpose (it is what goldens and scripts read), so color cannot be forced into it.");

        return TerminalProfile.Detect(
            cmd.HasSwitch("--no-color"),
            cmd.HasSwitch("--quiet"),
            cmd.HasSwitch("--force-color"));
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Top-level CLI boundary: every failure must become a clean message + exit code, never a stack trace. --debug re-surfaces details.")]
    internal static async Task<int> Run(string[] args)
    {
        var cmd = new CommandLine(args, ValueFlags);
        var debug = cmd.HasSwitch("--debug");

        try
        {
            RejectUnknownFlags(args, cmd.Verb);
            return cmd.Verb switch
            {
                "play" => await PlayCommand.RunAsync(cmd).ConfigureAwait(false),
                "demo" => await DemoCommand.RunAsync(cmd).ConfigureAwait(false),
                "replay" => ReplayCommand.Run(cmd),
                "inspect" => InspectCommand.Run(cmd),
                "selfcheck" => SelfCheckCommand.Run(cmd),
                "help" or "--help" or "-h" => Usage(ExitCodes.Ok),
                "" => await CoverCardFlowAsync().ConfigureAwait(false),
                _ => Unknown(cmd.Verb),
            };
        }
        catch (UsageException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine();
            return Usage(ExitCodes.Usage);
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

    // Which hint, if any. A hint must be true of the fault it follows: a locked file, a full disk, a torn vault, a
    // truncated history and the sample's own invariant failures are not key problems, and a hint that sends the
    // player hunting for a key that does not exist is worse than none (docs/chronicles.md, "The inspector tells you
    // exactly what went wrong", ADR-0039, records the same trap in the inspector). So silence is a valid answer —
    // the exception's own message is still printed above it, and --debug still prints the whole thing.
    internal static string? HintFor(Exception ex) => ex switch
    {
        // The vault is a copy of the book; a torn restore says nothing about the book's keys. StoreComposition's
        // own comment asks the caller to translate this to fiction rather than leak a stack trace.
        IncompleteRestoreException => "the vault copy is incomplete, so nothing was restored from it. Restore from a complete vault copy before you play it.",
        // The open failures a consumer acts on arrive as one StoreOpenException whose Failure names the cause, so the
        // hint matches the cause rather than a message or a SQLite result code. Only a wrong key or a file that is not
        // a database is evidence about the book's keys; a directory in the way or a missing folder is not.
        StoreOpenException { Failure: StoreOpenFailure.NotADatabaseOrWrongKey } or CryptographicException =>
            "the save may not be an Ink & Echo book, or it may be encrypted with a different key.",
        StoreOpenException { Failure: StoreOpenFailure.CannotOpen } =>
            "the book could not be opened at that path: check the name, and that a folder is not sitting where the file should be.",
        Microsoft.Data.Sqlite.SqliteException => "the storage engine refused the book; the message above is what it reported.",
        FileNotFoundException or DirectoryNotFoundException => "no book at that path: play one first, or check the name.",
        UnauthorizedAccessException => "no permission to read or write there.",
        IOException => "the file could not be read or written: another program may hold it, or the disk may be full.",
        TruncatedHistoryException => "this book's history has been truncated below the point being read, so it cannot be rebuilt.",
        _ => null, // an unexpected fault: the message above is all that is honestly known
    };

    // The no-argument path — a GUI double-click. Show how to play and wait for a key so the window never
    // flashes and vanishes (the whole reason a cold-open player never gets to see anything); then launch what
    // they chose. A piped / CI invocation (redirected stdin) just prints usage and leaves — it must never
    // block on a key.
    private static async Task<int> CoverCardFlowAsync()
    {
        if (Console.IsInputRedirected)
            return Usage(ExitCodes.Ok);

        var profile = TerminalProfile.Detect(noColorFlag: false, quietFlag: false);
        var key = CoverCard.Show(HowToPlay.Lines(CardKind.Launch, profile.UseColor), waitForKey: true);

        var choice = char.ToLowerInvariant(key.KeyChar);
        if (choice == 'q' || key.Key == ConsoleKey.Escape)
            return ExitCodes.Ok; // they chose to quit — the window closes, as expected

        var result = choice == 'd'
            ? await DemoCommand.RunAsync(new CommandLine(["demo"], ValueFlags)).ConfigureAwait(false)
            : await PlayCommand.RunAsync(new CommandLine(["play"], ValueFlags)).ConfigureAwait(false);

        // Never flash-and-vanish: hold the window after the game ends so the final screen is readable.
        Console.WriteLine();
        Console.Write("  Press any key to close.");
        Console.ReadKey(intercept: true);
        return result;
    }

    private static int Unknown(string verb)
    {
        Console.Error.WriteLine($"Unknown command '{verb}'.");
        Console.Error.WriteLine();
        return Usage(ExitCodes.Usage);
    }

    private static int Usage(int exitCode)
    {
        Console.WriteLine(UsageText);
        return exitCode;
    }

    internal const string UsageText =
        $"""
        Ink & Echo: a Metatron event-sourcing sample where the library is the antagonist.
        (Tip: double-click the executable to open a HOW-TO-PLAY card with a play / demo menu.)
        Each verb accepts only the flags listed for it; anything else is a usage error rather than a silent no-op.

        USAGE:
          play [db] [--name NAME] [--seed S] [--auto] [--rite] [--delay MS] [--quiet] [--no-color] [--force-color] [--debug]
              Play a scribe fleeing through a living book; every move is an append to an encrypted log, and
              the Echo is your own stream replayed twelve turns behind, and a dimmer second one from further
              back, closing as you descend. The log IS the save: quit and relaunch
              the same db to resume the exact turn. The game is MOVE-ONLY: arrows or hjkl, and a step does
              whatever it lands on - takes the ink, opens the door, presses the plate, descends the stairs.
              SPACE waits a turn on purpose, which is a real move against something twelve turns behind you.
              s shreds the last finished chapter, w/r walk-away/Rite at the end, {PageRenderer.HelpKeyName} help, {PageRenderer.AtlasKeyName} atlas, q quit.
              --auto watches the deterministic bot play (add --delay MS to slow it); with --rite the bot takes
              the Rite of Revocation at the final page instead of walking away.

          demo [--rite] [--delay MS] [--quiet] [--no-color] [--force-color] [--debug]
              Watch a full game play itself: a deterministic golden seed, no controls needed. Press any key
              to skip. This is the zero-reading way to see what the game is.
              --rite shows the other ending instead: a whole 720-turn book at full speed, ending in the Rite
              of Revocation, which destroys every chapter's key and leaves every copy dark.

          replay [db] [--quiet] [--no-color] [--force-color] [--debug]
              Watch a recorded session play back, turn by turn, rebuilt from the log alone: the log IS the
              debugger. Each frame is the book as it stood at the END of that turn, which is what you were
              looking at: same board, same distance, same lag. Replay draws one frame more than you saw: the
              state after your final turn, which the game never showed you because the run ended on it.
              Press any key to step, q to quit; a redirected stdin plays straight through. Refuses
              a tampered book (exit 3), the same fail-closed Oath play speaks.

          inspect [db] [sequence] [--quiet] [--no-color] [--force-color] [--debug]
              Time-travel: rebuild and show the book as it stood after any past event (the head by default).
              The forensic tool: it reports the Oath but proceeds even on a broken book. --quiet prints the
              one-line state snapshot instead of the page.

          COLOR:
              Color is on for an interactive terminal and off whenever stdout is redirected (escape codes
              would corrupt a captured trace) or NO_COLOR is set. --force-color overrides both of those, so
              `play ... --force-color | less -R` keeps its color. It cannot be combined with --no-color or
              --quiet; either pair is a usage error rather than a silent winner.

          selfcheck --count N --seed S [--out DIR] [--debug]
              Headless verification over N seeds from S: replay parity (fold + seed determinism) and a
              round-trip against a real encrypted SQLite store. Exits 3 with the failing seeds (and NDJSON
              traces to --out) on any divergence.

        Add --debug to any command for full error detail; while playing it also prints the stream and the two
        colliding versions behind a paradox, which is the optimistic-concurrency conflict the README names.
        """;
}
