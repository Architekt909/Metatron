using System.Globalization;

namespace Metatron.Scripts;

/// <summary>One option a script accepts.</summary>
/// <param name="Name">The long name without dashes, such as <c>verify</c>. Matched without regard to case.</param>
/// <param name="TakesValue">True when the option is followed by a value (<c>--count 5</c> or <c>--count=5</c>).</param>
/// <param name="Position">
/// When set, a bare argument in this position (0 for the first) also sets the option, so <c>soak 500 7</c> and
/// <c>soak --count 500 --seed 7</c> mean the same thing.
/// </param>
/// <param name="Repeatable">True when the option may be given more than once; read every value with <see cref="CommandLine.Values"/>.</param>
public sealed record OptionSpec(string Name, bool TakesValue = false, int? Position = null, bool Repeatable = false);

/// <summary>
/// A script's parsed arguments. Both spellings a contributor might type are accepted: the Unix form
/// (<c>--verify</c>, <c>--count=5</c>) and the PowerShell form (<c>-Verify</c>, <c>-Count 5</c>), because one C# job
/// serves both launchers and a contributor types whichever their shell makes natural. Anything not declared is refused
/// with a <see cref="UsageException"/> before the script does any work.
/// </summary>
public sealed class CommandLine
{
    private static readonly string[] HelpSpellings = ["-h", "--help", "-help", "-?", "/?"];

    private readonly Dictionary<string, List<string>> _values;

    private CommandLine(Dictionary<string, List<string>> values, IReadOnlyList<string> rest)
    {
        _values = values;
        Rest = rest;
    }

    /// <summary>The arguments after a bare <c>--</c>, verbatim. Empty unless the script allowed them.</summary>
    public IReadOnlyList<string> Rest { get; }

    /// <summary>True when any of <paramref name="arguments"/> asks for help.</summary>
    public static bool AsksForHelp(IEnumerable<string> arguments) =>
        arguments.TakeWhile(a => a != "--").Any(a => HelpSpellings.Contains(a, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Parses <paramref name="arguments"/> against <paramref name="options"/>. With <paramref name="allowRest"/>, a bare
    /// <c>--</c> ends option parsing and everything after it lands in <see cref="Rest"/>; without it, <c>--</c> is refused.
    /// </summary>
    /// <exception cref="UsageException">An argument is unknown, repeated, missing its value, or surplus.</exception>
    public static CommandLine Parse(IReadOnlyList<string> arguments, IReadOnlyList<OptionSpec> options, bool allowRest = false)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(options);

        var byName = options.ToDictionary(o => o.Name, StringComparer.OrdinalIgnoreCase);
        var positional = options.Where(o => o.Position is not null).OrderBy(o => o.Position).ToList();
        var values = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var rest = new List<string>();
        var nextPosition = 0;

        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i];
            if (argument == "--")
            {
                if (!allowRest)
                {
                    throw new UsageException("'--' is not accepted here: this script passes nothing through");
                }

                rest.AddRange(arguments.Skip(i + 1));
                break;
            }

            if (TryReadOptionName(argument, out var name, out var inlineValue))
            {
                if (!byName.TryGetValue(name, out var option))
                {
                    throw new UsageException($"unknown option '{argument}'");
                }

                string value;
                if (option.TakesValue)
                {
                    if (inlineValue is not null)
                    {
                        value = inlineValue;
                    }
                    else if (i + 1 < arguments.Count && !LooksLikeOption(arguments[i + 1]))
                    {
                        value = arguments[++i];
                    }
                    else
                    {
                        throw new UsageException($"option '{argument}' needs a value");
                    }
                }
                else
                {
                    if (inlineValue is not null)
                    {
                        throw new UsageException($"option '--{option.Name}' takes no value");
                    }

                    value = "true";
                }

                Add(values, option, value);
                continue;
            }

            // A bare argument binds to the next positional option that has not already been set by name.
            while (nextPosition < positional.Count && values.ContainsKey(positional[nextPosition].Name))
            {
                nextPosition++;
            }

            if (nextPosition >= positional.Count)
            {
                throw new UsageException($"unexpected argument '{argument}'");
            }

            Add(values, positional[nextPosition++], argument);
        }

        return new CommandLine(values, rest);
    }

    /// <summary>True when the option was given.</summary>
    public bool Has(string name) => _values.ContainsKey(name);

    /// <summary>The option's value, or null when it was not given.</summary>
    public string? Value(string name) => _values.TryGetValue(name, out var list) ? list[^1] : null;

    /// <summary>Every value given for a repeatable option, in order; empty when it was not given.</summary>
    public IReadOnlyList<string> Values(string name) => _values.TryGetValue(name, out var list) ? list : [];

    /// <summary>The option's value as a whole number of at least <paramref name="minimum"/>, or <paramref name="fallback"/>.</summary>
    /// <exception cref="UsageException">The value is not a whole number, or is below the minimum.</exception>
    public long Number(string name, long fallback, long minimum = long.MinValue)
    {
        var text = Value(name);
        if (text is null)
        {
            return fallback;
        }

        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            throw new UsageException($"'--{name}' must be a whole number, not '{text}'");
        }

        return parsed >= minimum
            ? parsed
            : throw new UsageException($"'--{name}' must be at least {minimum.ToString(CultureInfo.InvariantCulture)}, not {text}");
    }

    /// <summary>The option's value as a non-negative 64-bit number, or <paramref name="fallback"/>.</summary>
    /// <exception cref="UsageException">The value is not a non-negative whole number that fits in 64 bits.</exception>
    public ulong UnsignedNumber(string name, ulong fallback)
    {
        var text = Value(name);
        if (text is null)
        {
            return fallback;
        }

        return ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new UsageException($"'--{name}' must be a non-negative whole number, not '{text}'");
    }

    // True when the next argument is itself an option, so a value-taking option before it has no value: "--file
    // --verbose" is a missing file name, not a file called "--verbose". "--" and a negative number are not options.
    private static bool LooksLikeOption(string argument) => argument != "--" && TryReadOptionName(argument, out _, out _);

    // "--name", "--name=value", "-Name" and "-Name=value" are options. A single dash followed by one letter ("-v") is
    // taken as an option too, so a script can declare a short name. A lone "-", a negative number ("-1") and anything
    // that does not start with a dash are values: a number is refused by the typed getters with a message about its
    // range, which helps more than "unknown option".
    private static bool TryReadOptionName(string argument, out string name, out string? inlineValue)
    {
        name = string.Empty;
        inlineValue = null;
        if (argument.Length < 2 || argument[0] != '-' || char.IsAsciiDigit(argument[1]))
        {
            return false;
        }

        var body = argument[1] == '-' ? argument[2..] : argument[1..];
        if (body.Length == 0 || body[0] == '-')
        {
            return false;
        }

        var equals = body.IndexOf('=', StringComparison.Ordinal);
        if (equals >= 0)
        {
            inlineValue = body[(equals + 1)..];
            body = body[..equals];
        }

        name = body;
        return true;
    }

    private static void Add(Dictionary<string, List<string>> values, OptionSpec option, string value)
    {
        if (!values.TryGetValue(option.Name, out var list))
        {
            values[option.Name] = list = [];
        }
        else if (!option.Repeatable)
        {
            throw new UsageException($"option '--{option.Name}' was given more than once");
        }

        list.Add(value);
    }
}
