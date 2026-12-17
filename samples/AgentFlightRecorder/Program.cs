// The agent flight recorder, a companion to sample 16. Claude Code and OpenAI Codex start it from a hook once per event.
// `record` appends that the event happened (its names, ids and timing, never its content) to an encrypted Metatron log;
// `show` reads the log back and `verify` checks its keyed hash chain.
//
// A hook reads this program's exit code and, for some events, its standard output: so `record` prints nothing, and
// every failure is one line on standard error and exit code 1. Exit code 2 would block the agent's tool call.
//
//   record  [--home <folder>] [--unprotected-key]               one hook JSON object on standard input
//   show    [<session>] [--home <folder>] [--unprotected-key]   the sessions, or one session's events in log order
//   verify  [--home <folder>] [--unprotected-key]               exit 1 when the log fails its check
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using Metatron;
using Metatron.Samples.AgentFlightRecorder;
using Metatron.Sqlite;

const int Failed = 1;
const string Usage = "usage: AgentFlightRecorder record | show [<session>] | verify, then [--home <folder>] [--unprotected-key]";

// How long an agent can wait on one record. A log another writer holds, or a key store that does not answer, ends the
// record here instead of at the hook's timeout.
var recordBudget = TimeSpan.FromSeconds(5);

var unprotectedKey = false;
#pragma warning disable CA1031 // The program's boundary: every failure becomes one plain line and exit code 1.
try
{
    var verb = args.Length > 0 ? args[0] : "";
    (var session, var home, unprotectedKey) = ParseOptions(verb, args.AsSpan(Math.Min(1, args.Length)));
    switch (verb)
    {
        case "record":
            using (StartWatchdog(recordBudget))
            {
                var hookEvent = HookInput.Read(Console.OpenStandardInput());
                FlightLog.Record(home, unprotectedKey, hookEvent);
            }

            return 0;
        case "show":
            FlightLog.Show(home, unprotectedKey, session, Console.Out);
            return 0;
        default:
            return FlightLog.Verify(home, unprotectedKey, Console.Out) ? 0 : Failed;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine("AgentFlightRecorder: " + Describe(ex, unprotectedKey));
    return Failed;
}
#pragma warning restore CA1031

(string? Session, string Home, bool UnprotectedKey) ParseOptions(string verb, ReadOnlySpan<string> rest)
{
    if (verb is not ("record" or "show" or "verify"))
        throw new RecorderFailure(Usage);

    string? session = null;
    string? home = null;
    var unprotectedKey = false;
    for (var i = 0; i < rest.Length; i++)
    {
        switch (rest[i])
        {
            case "--home" when home is null && i + 1 < rest.Length && !string.IsNullOrWhiteSpace(rest[i + 1]) && !rest[i + 1].StartsWith('-'):
                home = Path.GetFullPath(rest[++i]);
                break;
            case "--home":
                throw new RecorderFailure("--home needs one folder, given once.");
            case "--unprotected-key":
                unprotectedKey = true;
                break;
            case var option when option.StartsWith('-'):
                throw new RecorderFailure($"unknown option '{option}'. {Usage}");
            case var name when verb == "show" && session is null:
                session = name;
                break;
            default:
                throw new RecorderFailure($"'{verb}' takes no argument '{rest[i]}'. {Usage}");
        }
    }

    return (session, home ?? FlightLog.DefaultHome(), unprotectedKey);
}

// Ends the process with exit code 1 when the budget runs out. A kill in the middle of an append is a crash the log
// survives: the append's transaction is either committed or rolled back on the next open.
static Timer StartWatchdog(TimeSpan budget) => new(
    _ =>
    {
        Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"AgentFlightRecorder: record did not finish within {budget.TotalSeconds} s; this event may be missing from the log."));
        Environment.Exit(Failed);
    },
    null, budget, Timeout.InfiniteTimeSpan);

// One line for each failure, in the program's own words: a library or system message can quote a path or a value, and
// this line must never quote the hook's input.
static string Describe(Exception ex, bool unprotectedKey) => ex switch
{
    RecorderFailure => ex.Message,
    CryptographicException when unprotectedKey =>
        "the log's keys are not plain key files in this home's keys folder, so the log was probably made without "
        + "--unprotected-key; run the command again without it.",
    StoreKeyMissingException missing =>
        $"the log's key '{missing.KeyName}' is not in the key store this call used, so the log was not opened. "
        + "A log made with --unprotected-key needs it on every call.",
    CryptographicException =>
        "the operating system's key store did not give the log's key: it may be locked or not running. "
        + "On a machine with no key store, use --unprotected-key from the first call on.",
    StoreOpenException { Failure: StoreOpenFailure.NotADatabaseOrWrongKey } =>
        "the log does not open with its key: the file is damaged, or it was written with another key.",
    StoreOpenException or StoreFileAccessException or StoreBusyException or StoreSchemaVersionException or DbException =>
        $"the log could not be opened, read or written ({ex.GetType().Name}).",
    IOException or UnauthorizedAccessException => $"a file in the home folder could not be read or written ({ex.GetType().Name}).",
    _ => $"an unexpected {ex.GetType().Name} stopped the command.",
};
