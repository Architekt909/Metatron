using System.Globalization;

namespace Metatron.Tool;

// The arguments that follow the verb: the `--name value` / `--flag` options and the database path, which may stand
// anywhere among them because it is the one argument that is neither an option nor an option's value. Every parse
// failure is a usage error (exit 1) with an actionable message, never a stack trace. An option is accepted only by a
// verb that reads it: an option a verb would ignore is refused, because a silently ignored `--stream` makes `export`
// dump every stream while the operator believes it dumped one.
internal sealed class CliOptions
{
    // The options each verb reads. The usage text lists the same sets.
    private static readonly Dictionary<string, HashSet<string>> VerbOptions = new(StringComparer.Ordinal)
    {
        ["inspect"] = new(StringComparer.Ordinal) { "password-env", "password", "last", "from", "limit", "stream" },
        ["stats"] = new(StringComparer.Ordinal) { "password-env", "password" },
        ["export"] = new(StringComparer.Ordinal) { "password-env", "password", "output", "allow-plaintext-export", "force" },
        ["verify"] = new(StringComparer.Ordinal) { "password-env", "password", "chain-key-env", "allow-legacy", "head" },
    };

    // Boolean (valueless) flags: their mere presence is the signal. Every other option must be followed by its
    // value; these are recognized as flags with no following value.
    private static readonly HashSet<string> BooleanFlags = new(StringComparer.Ordinal)
    {
        "allow-legacy", "allow-plaintext-export", "force", "head",
    };

    // Pairs of options a verb reads, but never together: with both given, one of them would be ignored.
    private static readonly (string First, string Second, string Reason)[] Conflicts =
    [
        ("password-env", "password", "give the password one way"),
        ("last", "from", "--last counts back from the newest event, while --from starts a forward listing"),
        ("last", "limit", "--last already sets how many events are shown"),
        ("head", "allow-legacy", "--allow-legacy applies to the full verify, and --head checks only the head anchor"),
    ];

    // The value stored for a present boolean flag. The flag's meaning is presence, not a value; callers test with
    // Has(name), so the stored string is never read.
    private const string FlagPresent = "true";

    private readonly Dictionary<string, string> _values;

    private CliOptions(string databasePath, Dictionary<string, string> values)
    {
        DatabasePath = databasePath;
        _values = values;
    }

    // The database path as given.
    public string DatabasePath { get; }

    // True for the four verbs the tool knows.
    public static bool IsVerb(string verb) => VerbOptions.ContainsKey(verb);

    // True when -h or --help stands where the database path or an option name belongs, never when it is the value of
    // the option before it. An unknown option is taken to carry a value, so its value is not read as a help request
    // either; Parse then reports the unknown option.
    public static bool AsksForHelp(ReadOnlySpan<string> args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--help" or "-h")
                return true;
            if (args[i].StartsWith("--", StringComparison.Ordinal) && !BooleanFlags.Contains(args[i][2..]))
                i++;
        }

        return false;
    }

    // Parses the arguments after a known verb. The caller has already checked the verb with IsVerb.
    public static CliOptions Parse(string verb, ReadOnlySpan<string> args)
    {
        var accepted = VerbOptions[verb];
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        string? databasePath = null;
        for (var i = 0; i < args.Length; i++)
        {
            var flag = args[i];
            if (!flag.StartsWith("--", StringComparison.Ordinal))
            {
                // The one argument that is not an option or an option's value is the database path; a second one is a
                // mistake, most often an option written without its dashes.
                if (databasePath is not null)
                {
                    throw CliError.Usage(
                        $"Unexpected argument '{flag}': the database path is already '{databasePath}', and options start with '--' (run 'metatron --help').");
                }

                databasePath = flag;
                continue;
            }

            var name = flag[2..];

            // Reject an unknown flag (e.g. the typo --passwrod) loudly instead of silently ignoring it — which
            // would otherwise open the DB unencrypted and surface a confusing downstream error.
            if (!accepted.Contains(name))
            {
                throw CliError.Usage(VerbOptions.Values.Any(options => options.Contains(name))
                    ? $"Option '--{name}' does not apply to '{verb}' (run 'metatron --help')."
                    : $"Unknown option '--{name}' (run 'metatron --help').");
            }

            // A second value for the same option would silently replace the first.
            if (values.ContainsKey(name))
                throw CliError.Usage($"Option '--{name}' is given more than once.");

            // A boolean flag is presence-only — it takes no value, so don't consume the next token.
            if (BooleanFlags.Contains(name))
            {
                values[name] = FlagPresent;
                continue;
            }

            if (i + 1 >= args.Length)
                throw CliError.Usage($"Option '{flag}' requires a value (run 'metatron --help').");
            // No option has a meaningful empty or whitespace-only value: an empty file name, stream id, variable name
            // or number is a mistake in the command line (often an unset or quoted-empty shell variable), so it is
            // refused here rather than failing later with a message that does not name the option. That includes a
            // --password of spaces, refused rather than guessed at; --password-env still passes such a password.
            if (string.IsNullOrWhiteSpace(args[i + 1]))
                throw CliError.Usage($"Option '{flag}' requires a value that is not empty or whitespace-only.");
            values[name] = args[i + 1];
            i++;
        }

        foreach (var (first, second, reason) in Conflicts)
        {
            if (values.ContainsKey(first) && values.ContainsKey(second))
                throw CliError.Usage($"Options '--{first}' and '--{second}' cannot be used together: {reason}.");
        }

        return databasePath is null
            ? throw CliError.Usage($"'{verb}' needs a database path: metatron {verb} <db> [options] (run 'metatron --help').")
            : new CliOptions(databasePath, values);
    }

    public bool Has(string name) => _values.ContainsKey(name);

    public bool TryGet(string name, out string value) => _values.TryGetValue(name, out value!);

    // Parses a numeric option with an actionable error for non-numeric, overflow, or out-of-range values, and
    // enforces a minimum — so e.g. --limit/--last must be >= 1 and a negative value can never become an unbounded
    // SQLite LIMIT (which would silently dump the whole log).
    public long GetLong(string name, long defaultValue, long min)
    {
        if (!_values.TryGetValue(name, out var raw))
            return defaultValue;
        if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            throw CliError.Usage($"--{name} must be an integer, got '{raw}'.");
        if (value < min)
            throw CliError.Usage(string.Create(CultureInfo.InvariantCulture, $"--{name} must be >= {min}, got {value}."));
        return value;
    }

    public string? ResolvePassword()
    {
        if (_values.TryGetValue("password-env", out var variable))
        {
            var fromEnv = Environment.GetEnvironmentVariable(variable);
            return string.IsNullOrEmpty(fromEnv)
                ? throw CliError.Usage($"Environment variable '{variable}' is empty or unset.")
                : fromEnv;
        }

        return _values.TryGetValue("password", out var password) ? password : null;
    }

    // The optional HMAC chain key for verification: hex-encoded, supplied via an env var (never on the command
    // line, where it would leak into shell history / process listings). Null means an unkeyed SHA-256 chain.
    // Shared by the full walk and the --head check so both honor --chain-key-env identically.
    public byte[]? ResolveChainKey()
    {
        if (!_values.TryGetValue("chain-key-env", out var keyVariable))
            return null;
        var hex = Environment.GetEnvironmentVariable(keyVariable);
        if (string.IsNullOrEmpty(hex))
            throw CliError.Usage($"Environment variable '{keyVariable}' is empty or unset.");

        try
        {
            return Convert.FromHexString(hex);
        }
        catch (FormatException)
        {
            throw CliError.Usage($"Environment variable '{keyVariable}' does not hold a hex-encoded key.");
        }
    }
}
