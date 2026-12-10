using System.Globalization;

namespace DragonSlime.Cli;

/*
  CommandLine — a tiny, defensive, hand-rolled parser. A handful of verbs do not justify a parser dependency
  (the same call the kernel's own CLI made), and a hand-rolled one is itself legible sample code.

  It splits argv into: the verb, positional arguments, value flags (--name value), and boolean switches
  (--quiet). Nothing here lets hostile input escape as an unhandled exception — bad input raises a
  UsageException with an actionable message, which the top-level turns into "you typed it wrong" + usage +
  exit 1. Input is assumed hostile: a flag that is absent falls back to its default, junk numbers are
  rejected cleanly by the typed getters below, and a value flag given with nothing after it is refused right
  here, at parse time, rather than silently degrading to a valueless switch. Unknown flags stay harmless in
  this parser and are refused one layer up, by the verb that knows what it reads
  (DragonSlimeCli.RejectUnknownFlags) — the parser has no way to know which verb accepts what.
*/
internal sealed class CommandLine
{
    // Flags that consume the following token as their value; everything else starting with -- is a switch.
    private static readonly HashSet<string> ValueFlags =
        new(StringComparer.Ordinal) { "--count", "--seed", "--out", "--name" };

    private readonly List<string> _positionals = [];
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
    private readonly HashSet<string> _switches = new(StringComparer.Ordinal);

    internal CommandLine(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        Verb = args.Count > 0 ? args[0] : string.Empty;

        for (var i = 1; i < args.Count; i++)
        {
            var token = args[i];
            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                if (ValueFlags.Contains(token))
                {
                    // A value flag given at all must have a value: an absent flag falls back to its default
                    // below, but one typed with nothing after it is a usage error, not a silent default —
                    // the same shape `metatron`'s own CLI already refuses.
                    if (i + 1 >= args.Count)
                        throw new UsageException(string.Create(CultureInfo.InvariantCulture, $"'{token}' requires a value."));
                    _values[token] = args[++i];
                }
                else
                {
                    _switches.Add(token);
                }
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

    // Every `--flag` token seen, switches and value flags alike, so the dispatcher can refuse one this verb does
    // not read. Value flags belong here too: `selfcheck --name x` is as much a mistake as `--sead 7`.
    internal IEnumerable<string> Flags => _switches.Concat(_values.Keys);

    internal string? Value(string name) => _values.TryGetValue(name, out var value) ? value : null;

    // An integer flag with a default and an inclusive [min,max] range. Out-of-range or non-numeric input is
    // a usage error, not a crash.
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
