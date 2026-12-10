using System.Globalization;

namespace MetatronGameKit.Cli;

/*
  CommandLine — a tiny, defensive, hand-rolled arg parser. A handful of verbs do not justify a parser
  dependency (the same call the library's own CLI made), and a hand-rolled one is itself legible sample code.

  Lifted from DragonSlime's CommandLine (samples/DragonSlime/Cli/CommandLine.cs) — see ADR-0080. It differs
  from that copy in four ways:
    * the set of value flags (the "--x value" flags, as opposed to boolean switches) is supplied by the
      caller, because each game has its own flags;
    * a value flag with nothing after it becomes a switch here, where DragonSlime's copy refuses it at parse
      time — the game refuses it instead (InkAndEchoCli.RejectUnknownFlags), before any verb runs;
    * it has no list of the flags it saw, because the game checks unknown flags against the raw arguments;
    * it adds RejectConflict, for two switches that contradict each other.

  It splits argv into: the verb, positional arguments, value flags (--name value), and boolean switches
  (--quiet). The typed getters never throw on hostile input — they raise a UsageException with an actionable
  message, which the game's top-level turns into "you typed it wrong" + usage + exit 1. Input is assumed
  hostile: unknown flags become harmless switches, an absent flag falls back to its default, junk numbers are
  rejected cleanly.
*/
internal sealed class CommandLine
{
    private readonly List<string> _positionals = [];
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
    private readonly HashSet<string> _switches = new(StringComparer.Ordinal);

    // `valueFlags` are the flags that consume the following token as their value (e.g. "--seed", "--count").
    // Anything else starting with "--" is treated as a boolean switch.
    internal CommandLine(IReadOnlyList<string> args, IReadOnlySet<string> valueFlags)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(valueFlags);

        Verb = args.Count > 0 ? args[0] : string.Empty;

        for (var i = 1; i < args.Count; i++)
        {
            var token = args[i];
            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                if (valueFlags.Contains(token) && i + 1 < args.Count)
                    _values[token] = args[++i];
                else
                    _switches.Add(token);
            }
            else
            {
                _positionals.Add(token);
            }
        }
    }

    internal string Verb { get; }

    internal IReadOnlyList<string> Positionals => _positionals;

    internal bool HasSwitch(string name) => _switches.Contains(name);

    // Two switches that contradict each other are a usage error, not a silent precedence rule the caller has
    // to discover by experiment. Name both flags and say what to do instead — that is the difference between
    // a user fixing it on the next try and a user guessing which flag quietly won.
    internal void RejectConflict(string first, string second, string guidance)
    {
        if (HasSwitch(first) && HasSwitch(second))
        {
            throw new UsageException(string.Create(
                CultureInfo.InvariantCulture,
                $"{first} and {second} cannot be used together. {guidance}"));
        }
    }

    internal string? Value(string name) => _values.TryGetValue(name, out var value) ? value : null;

    // An integer flag with a default and an inclusive [min,max] range. Out-of-range or non-numeric input is
    // a usage error, not a crash. InvariantCulture keeps parsing identical on every machine locale.
    internal int IntValue(string name, int fallback, int min, int max)
    {
        var raw = Value(name);
        if (raw is null)
            return fallback;
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < min || value > max)
            throw new UsageException(string.Create(CultureInfo.InvariantCulture, $"{name} must be an integer in [{min}, {max}] (got '{raw}')."));
        return value;
    }

    internal ulong UInt64Value(string name, ulong fallback)
    {
        var raw = Value(name);
        if (raw is null)
            return fallback;
        if (!ulong.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            throw new UsageException(string.Create(CultureInfo.InvariantCulture, $"{name} must be a non-negative integer (got '{raw}')."));
        return value;
    }
}
