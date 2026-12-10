using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using Metatron.Sqlite;
using Microsoft.Data.Sqlite;

namespace Metatron.Tool;

/// <summary>
/// The <c>metatron</c> CLI (Metatron ADR-0016): a read-only inspector for Metatron event-store databases.
/// Verbs: <c>inspect</c> (list events), <c>stats</c> (storage/stream sizes), <c>export</c> (NDJSON trace),
/// <c>verify</c> (structural + hash-chain integrity — walks the ADR-0017 tamper-evident chain, keyed
/// HMAC-SHA256 with <c>--chain-key-env</c> or unkeyed SHA-256 without it; <c>--head</c> for a fast O(1)
/// head-only check without a full chain walk).
/// Never constructs <c>SqliteEventStore</c> (its ctor runs migrations — a write); opens in SQLite's
/// read-only mode only and issues only SELECT/PRAGMA reads. This type is the single entry point: it
/// dispatches to one class per verb and maps every failure to a documented exit code (ADR-0039), with a
/// last-resort handler so that no input ends in a stack trace.
/// </summary>
internal static class Program
{
    private static readonly string Usage = string.Create(
        CultureInfo.InvariantCulture,
        $"""
        metatron: read-only inspector for Metatron event-store databases

        usage:
          metatron inspect <db> [--password-env VAR | --password PW] [--last N] [--from SEQ] [--limit N] [--stream ID]
          metatron stats   <db> [--password-env VAR | --password PW]
          metatron export  <db> [--password-env VAR | --password PW] [--output FILE] [--allow-plaintext-export] [--force]
          metatron verify  <db> [--password-env VAR | --password PW] [--chain-key-env VAR] [--allow-legacy] [--head]
          metatron --version
          metatron --help

        The database path <db> may stand before, between or after the options.

        options (each applies only to the verbs named beside it; any other is a usage error):
          --password-env VAR  read the database password from environment variable VAR (preferred:
                              keeps the secret out of shell history)
          --password PW       the database password directly (dev convenience); not with --password-env
          --last N            inspect: show only the newest N events (of stream ID, with --stream);
                              not with --from or --limit
          --from SEQ          inspect: show events with sequence > SEQ
          --limit N           inspect: cap the number of events shown (default {InspectVerb.DefaultLimit})
          --stream ID         inspect: only events in stream ID
          --output FILE       export: write NDJSON to FILE instead of stdout. A new or ordinary FILE is
                              written to FILE.partial and renamed to FILE only when complete; a link, a
                              device (/dev/null, NUL) or a pipe is written directly. A killed export
                              leaves the events written so far, decoded plaintext for an encrypted
                              store: in FILE.partial, or in the file a link leads to
          --allow-plaintext-export  export: acknowledge that exporting an ENCRYPTED store writes DECODED
                              plaintext events; REQUIRED for such a store (to stdout also needs --force)
          --force             export: permit a plaintext export to stdout (a terminal / CI log is the
                              easiest place to leak the clear text). Use with --allow-plaintext-export
          --chain-key-env VAR verify: hex-encoded HMAC chain key from environment variable VAR
                              (omit for unkeyed SHA-256 chains)
          --allow-legacy      verify: inspect a log written before Metatron 0.14, which has NO tamper-evident
                              hash chain, without failing (otherwise a totally unprotected log is a 'cannot
                              verify' error, code 7); not with --head
          --head              verify: O(1) head-only check: reads the committed head anchor and reports its
                              integrity status without walking the full chain. Catches tail-truncation and
                              head-regression in one read. Honest boundary: a content rewrite of any row
                              BELOW the last verified watermark is NOT caught by this check alone; use a full
                              verify (without --head) as the periodic backstop.
          --version, -v       print the version of this tool

        exit codes:
          0  ok
          1  usage error (a bad verb or option, an --output that is a folder, the database, or one of its files,
             an --output the tool cannot tell from the database, or a new or ordinary --output whose FILE.partial
             already exists)
          2  failure (a file that is locked or cannot be read or written, a refused plaintext export, or an
             unexpected error)
          3  verify found integrity problems (including a damaged row, reported at its sequence, and a chained log
             with no head anchor). With --chain-key-env, this includes a chain that does not recompute under the
             key: the log was changed, or the key is not the writer's. A keyed log written before the head anchor
             existed also exits 3 for its missing anchor, even with the writer's key
          4  database file not found
          5  cannot open: the database is encrypted and the key is missing or wrong (pass --password-env/--password).
             It is the fallback: any file SQLite cannot read that none of the checks for 6 catches (a binary file
             of another format, UTF-16 text) gives 5, because without the key it looks encrypted
          6  not a Metatron database (a folder, an empty file, a file under 100 bytes, an unencrypted SQLite file
             that will not open, a UTF-8 text file, or a SQLite database without a Metatron events table)
          7  verify cannot run: the database has no tamper-evident hash chain (pass --allow-legacy to inspect it anyway)
          8  the database is corrupt: a stored page or an event row is damaged (disk rot, a torn write, or an edit
             outside Metatron). Restore from a backup or replica
          9  verify cannot run: the hash chain appears keyed and no chain key was given (pass the writer's key
             with --chain-key-env)
        """);

    /// <summary>
    /// Real entry point used by the dotnet tool host. Delegates to <see cref="Run"/> with
    /// <see cref="Console.Out"/> and <see cref="Console.Error"/> so production behaviour is unchanged.
    /// </summary>
    public static int Main(string[] args)
    {
        // Pin the console to UTF-8 (no BOM) before capturing Console.Out: export/inspect emit a byte-identical,
        // cross-platform NDJSON trace, but a Windows console defaults to the OEM code page, so
        // `metatron export db > events.ndjson` there silently transcodes non-ASCII payloads to '?'. The same
        // command is UTF-8 on Linux/macOS and via `--output FILE`; pin the stdout path to match. Setting the encoding
        // replaces Console.Out with a UTF-8 writer, so it must happen before the Run call reads Console.Out.
        // Guarded: the setter can throw when stdout is an unusual handle — a correctness nicety must never break
        // the tool.
        try { Console.OutputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false); }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException) { /* keep the host default */ }
        return Run(args, Console.Out, Console.Error);
    }

    /// <summary>
    /// Testable entry point: callers supply their own <paramref name="stdout"/> and
    /// <paramref name="stderr"/> writers instead of the process-global <see cref="Console"/> streams.
    /// Avoids <see cref="Console.SetOut"/> / <see cref="Console.SetError"/> redirection, which is not
    /// safe under xUnit's default parallel-by-class test execution — concurrent writes from other test
    /// classes contaminate the captured stream and cause spurious NDJSON parse failures.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The process boundary: the last-resort handler turns an unclassified failure into exit 2 and a message instead of a stack trace.")]
    internal static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        // The database path as given, for failures that surface after the verb has started reading.
        var dbPath = "";
        try
        {
            // Explicit help to stdout (exit 0): the README tells users to run `metatron --help`, and a help
            // request is not an error. No args also shows help, and so does --help after a verb (`metatron verify
            // --help`), where it would otherwise be read as the database path, or where an option name belongs. The
            // value of an option is never a help request: `--stream -h` names the stream "-h".
            if (args.Length == 0 || args[0] is "help" or "/?" or "--help" or "-h" || CliOptions.AsksForHelp(args.AsSpan(1)))
            {
                stdout.WriteLine(Usage);
                return ExitCode.Ok;
            }

            if (args[0] is "--version" or "-v")
            {
                if (args.Length > 1)
                    throw CliError.Usage($"'{args[0]}' takes no other arguments (run 'metatron --help').");
                stdout.WriteLine($"metatron {ToolVersion()}");
                return ExitCode.Ok;
            }

            // Usage errors must not depend on a readable database — validate the verb and its options before any I/O.
            // The verb comes first, because which options are valid depends on it. An unknown verb gets one line naming
            // it and a pointer to the help: the whole help would bury the one line that says what was wrong.
            var verb = args[0].ToLowerInvariant();
            if (!CliOptions.IsVerb(verb))
            {
                throw CliError.Usage(
                    $"metatron: unknown verb '{args[0]}' (the verbs are inspect, stats, export and verify). Run 'metatron --help' for usage.");
            }

            var options = CliOptions.Parse(verb, args.AsSpan(1));
            dbPath = options.DatabasePath;

            // A folder exists but is no database file; "not found" would send the operator looking for a path that is there.
            if (Directory.Exists(dbPath))
                throw new CliError(ExitCode.NotADatabase, $"metatron: '{dbPath}' is a folder, not a database file, so it is not a Metatron database.");
            // A path that does not exist may be a SQLite file: URI pasted from an application, whose query can hold a key.
            if (!File.Exists(dbPath))
                throw new CliError(ExitCode.DatabaseNotFound, $"Database not found: {FileNamedDataSource.ForMessage(dbPath)}");

            var password = options.ResolvePassword();
            using var connection = DatabaseOpener.Open(dbPath, password);
            return verb switch
            {
                "inspect" => InspectVerb.Run(connection, options, stdout),
                "stats" => StatsVerb.Run(connection, stdout),
                // A password means the store is encrypted at rest, so its decoded export is a plaintext export
                // of an encrypted store — gated behind an explicit acknowledgement (ADR-0039).
                "export" => ExportVerb.Run(connection, dbPath, options, stdout, stderr, sourceEncrypted: !string.IsNullOrEmpty(password)),
                _ => VerifyVerb.Run(connection, options, stdout, stderr),
            };
        }
        catch (CliError ex)
        {
            // Already classified at the throw site: print its actionable message and return its specific code.
            stderr.WriteLine(ex.Message);
            return ex.ExitCode;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteResultCode.Corrupt)
        {
            // A valid Metatron database whose stored page is malformed (disk rot, a torn write, a bit flip).
            // Distinct from a wrong-key / foreign file (SQLITE_NOTADB -> NotADatabase, classified at Open): this DB
            // opened cleanly and the damage only surfaced mid-read (verify/inspect/stats/export), so it lands here
            // rather than at Open. Never leak the raw "...disk image is malformed" vendor string — give the operator
            // the one move that helps. Through SQLite3MultipleCiphers' layer (a keyed database), a page the system
            // refused reaches SQLite as the buffer as it was, zeros or stale bytes, and is reported the same way; so a
            // locked file is ruled out first: "restore from a backup" is the wrong move for a file that is only in use.
            if (ReportedUnreadable(dbPath, stderr))
                return ExitCode.Failure;
            stderr.WriteLine("metatron: the database is corrupt: a stored page is damaged (disk rot or a torn write). " +
                "The inspector cannot read past the damage; restore from a backup or a replica.");
            return ExitCode.Corrupt;
        }
        catch (SqliteException ex)
        {
            // Any other SQLite failure after a clean open: a lock a writer took mid-read, or an I/O error. Described
            // in plain words with what to do, never as the raw vendor string. An I/O error is most often a read the
            // operating system refused, and the file's own bytes then say why.
            if (ex.SqliteErrorCode == SqliteResultCode.IoError && ReportedUnreadable(dbPath, stderr))
                return ExitCode.Failure;
            stderr.WriteLine($"metatron: cannot read '{dbPath}': {SqliteFailure.Describe(ex)}");
            return ExitCode.Failure;
        }
        catch (InvalidDataException ex)
        {
            // A damaged row: a value the store never writes (a NULL, an out-of-range integer, an unparseable
            // timestamp, an unknown codec) or a payload that does not decode, including a compressed frame that
            // declares more than a stored value can hold. EventReader names the row. A page
            // SQLite3MultipleCiphers' layer was refused reaches SQLite as the buffer as it was, zeros or stale bytes,
            // which can decode as such a row, so a locked file is ruled out first.
            if (ReportedUnreadable(dbPath, stderr))
                return ExitCode.Failure;
            stderr.WriteLine($"metatron: {ex.Message} The inspector cannot read past it: restore the database from a backup or a replica.");
            return ExitCode.Corrupt;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file system refused a read or a write the verb classified no further: a full disk, a closed output
            // pipe, a file another program holds. The runtime's message names the file and the cause.
            stderr.WriteLine($"metatron: {ex.Message}");
            return ExitCode.Failure;
        }
        catch (Exception ex)
        {
            // The last resort, so that no input ends in a stack trace. Every failure the inspector understands is
            // classified above; reaching here is a defect in the inspector, reported as one, with the detail a
            // maintainer needs and without the trace.
            stderr.WriteLine($"metatron: internal error ({ex.GetType().Name}: {ex.Message}). This is a bug in the inspector; please report it with the command you ran.");
            return ExitCode.Failure;
        }
    }

    // Before a verdict that the database is damaged, or a report of an I/O error: reads every byte of it and of its
    // write-ahead log, and when the operating system refuses any of them, reports that instead (exit 2) and returns
    // true. The path is empty only when the failure came before the command line named a database, and then there is
    // no file to rule out.
    private static bool ReportedUnreadable(string dbPath, TextWriter stderr)
    {
        if (dbPath.Length == 0 || FileReadability.WhyDatabaseUnreadable(dbPath) is not { } unreadable)
            return false;

        stderr.WriteLine($"metatron: cannot read '{dbPath}': {unreadable}");
        return true;
    }

    // The tool's release version: the informational version the SDK stamps from the project's <Version>, which is the
    // package version, without any "+<metadata>" suffix. The numeric
    // assembly version stands in only for a build without the attribute.
    private static string ToolVersion()
    {
        var assembly = typeof(Program).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var release = informational?.Split('+', 2)[0];
        if (!string.IsNullOrEmpty(release))
            return release;

        var version = assembly.GetName().Version;
        return version is null
            ? "unknown"
            : string.Create(CultureInfo.InvariantCulture, $"{version.Major}.{version.Minor}.{version.Build}");
    }
}
