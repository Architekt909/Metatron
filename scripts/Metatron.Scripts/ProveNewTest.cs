namespace Metatron.Scripts;

/// <summary>
/// The decisions of the <c>prove-new-test</c> job that can be checked without running a test: its arguments (the Unix
/// and the PowerShell spelling of each), where a named file sits in the repository, and what a test run's transcript
/// says about the tests it selected.
/// </summary>
public static class ProveNewTest
{
    /// <summary>The exit code for a proven test: it failed against the base and passes on this tree.</summary>
    public const int Proven = 0;

    /// <summary>The exit code for a vacuous test: it passed against the base, so it cannot fail.</summary>
    public const int Vacuous = 1;

    /// <summary>
    /// The exit code when no verdict is possible: a bad argument, the tests do not pass on this tree, the base does
    /// not compile with them, or the filter selects nothing.
    /// </summary>
    public const int Inconclusive = 2;

    // VSTest prints this, and exits 0, when a --filter selects no test at all; a run that ran nothing proves nothing.
    private const string NoTestMatchedMessage = "No test matches the given testcase filter";

    // --file (the Unix spelling) and -TestFiles (the PowerShell spelling, which also takes a comma list) are the same
    // repeatable option.
    private static readonly string[] FileOptionNames = ["file", "TestFiles"];

    /// <summary>
    /// The options the job accepts, once <see cref="NormalizeFileArguments"/> has turned every file-list spelling
    /// into <c>--file</c>.
    /// </summary>
    public static IReadOnlyList<OptionSpec> Options { get; } =
    [
        new("filter", TakesValue: true),
        new("project", TakesValue: true),
        new("file", TakesValue: true, Repeatable: true),
        new("base", TakesValue: true),
    ];

    /// <summary>
    /// Rewrites the file list into one <c>--file</c> per file, so every way of passing several files reaches the
    /// parser in the same form: repeated (<c>--file a --file b</c>), comma-separated (<c>-TestFiles a,b</c>, the form
    /// PowerShell passes on from <c>pwsh -File</c>), or one after another (<c>-TestFiles a b</c>, the form PowerShell
    /// passes on when it expands an array written inside a session). Every other argument is kept as it is.
    /// </summary>
    public static IReadOnlyList<string> NormalizeFileArguments(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var normalized = new List<string>();
        for (var i = 0; i < arguments.Count; i++)
        {
            if (!TryReadFileOption(arguments[i], out var inlineValue))
            {
                normalized.Add(arguments[i]);
                continue;
            }

            var option = arguments[i];
            var values = new List<string>();
            if (inlineValue is not null)
            {
                values.Add(inlineValue);
            }

            // The values run to the next option. A file path never starts with a dash, so this cannot swallow one.
            while (i + 1 < arguments.Count && !arguments[i + 1].StartsWith('-'))
            {
                values.Add(arguments[++i]);
            }

            var files = values.SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
            if (files.Count == 0)
            {
                throw new UsageException($"option '{option}' needs a test file");
            }

            foreach (var file in files)
            {
                normalized.Add("--file");
                normalized.Add(file);
            }
        }

        return normalized;
    }

    /// <summary>
    /// <paramref name="path"/> relative to <paramref name="root"/>, with forward slashes, whether it was typed relative
    /// to the root or as a full path inside it.
    /// </summary>
    /// <exception cref="UsageException">The path points outside the repository.</exception>
    public static string RepoRelative(string root, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var relative = Path.GetRelativePath(root, Path.GetFullPath(path, root));
        if (Path.IsPathRooted(relative) || relative.Split('/', '\\')[0] == "..")
        {
            throw new UsageException($"'{path}' is outside the repository; name a file inside it");
        }

        return relative.Replace('\\', '/');
    }

    /// <summary>True when a test run's <paramref name="transcript"/> says its filter selected no test.</summary>
    public static bool SelectedNoTest(string transcript)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        return transcript.Contains(NoTestMatchedMessage, StringComparison.Ordinal);
    }

    private static bool TryReadFileOption(string argument, out string? inlineValue)
    {
        inlineValue = null;
        var body = argument.StartsWith("--", StringComparison.Ordinal) ? argument[2..]
            : argument.StartsWith('-') ? argument[1..]
            : null;
        if (body is null)
        {
            return false;
        }

        var equals = body.IndexOf('=', StringComparison.Ordinal);
        var name = equals >= 0 ? body[..equals] : body;
        if (!FileOptionNames.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        inlineValue = equals >= 0 ? body[(equals + 1)..] : null;
        return true;
    }
}
