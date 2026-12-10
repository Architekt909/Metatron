namespace Metatron.Scripts;

/// <summary>Which tests a change can reach.</summary>
/// <param name="SharedInputs">
/// The changed shared build inputs. When there is one, every project may compile differently, so the whole fast set
/// runs and <paramref name="Projects"/> is not used.
/// </param>
/// <param name="Projects">The test projects (folders relative to the root) that observe the changed paths, in ordinal order.</param>
public sealed record AffectedSelection(IReadOnlyList<string> SharedInputs, IReadOnlyList<string> Projects)
{
    /// <summary>True when a shared build input changed and the whole fast set must run.</summary>
    public bool RunsWholeFastSet => SharedInputs.Count > 0;
}

/// <summary>
/// Maps the paths a change touches to the test projects that can observe them, and runs only those, with the fast
/// filter. It is how the commit hook stays fast: a docs-only commit runs no tests, and a change to one sample runs
/// that sample's tests. The full suite runs before a push, not here.
/// </summary>
public static class AffectedTests
{
    // Files that change how every project builds: a Directory.Build.props, .targets or Directory.Packages.props at any
    // depth reaches every project beneath it, as does an .editorconfig (it sets analyzer severities). Matched on the
    // file name, without regard to case, because Windows and macOS file systems treat those spellings as one file.
    private static readonly string[] SharedFileNames =
        ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", ".editorconfig"];

    // Root files that change how every project builds or restores.
    private static readonly string[] SharedRootFiles = [GateSteps.Solution, "global.json", "nuget.config"];

    // Path prefix -> the test projects that observe it. The first matching prefix wins. Matching ignores case, so a
    // path spelled differently on a case-insensitive file system still selects its tests; the cost of a false match
    // is only a test project that runs when it did not have to.
    private static readonly (string Prefix, string[] Projects)[] Rules =
    [
        // The library and its adapter: only the library's suite covers them.
        ("src/", ["tests/Metatron.Tests"]),

        // Ink & Echo is built on the game kit and DragonSlime is standalone, so a kit change reaches two suites.
        ("samples/MetatronGameKit/", ["tests/MetatronGameKit.Tests", "tests/InkAndEcho.Tests"]),
        ("samples/InkAndEcho/", ["tests/InkAndEcho.Tests"]),
        ("samples/DragonSlime/", ["tests/DragonSlime.Tests"]),

        // A test project tests itself. The two out-of-process harnesses are driven by the library's suite
        // (CrossProcessChainTests builds the fork reproduction by path, and the suite builds the trim consumer), so a
        // change to either is observed there.
        ("tests/Metatron.Tests/", ["tests/Metatron.Tests"]),
        ("tests/Metatron.ForkRepro/", ["tests/Metatron.Tests"]),
        ("tests/Metatron.TrimConsumer/", ["tests/Metatron.Tests"]),
        ("tests/InkAndEcho.Tests/", ["tests/InkAndEcho.Tests"]),
        ("tests/MetatronGameKit.Tests/", ["tests/MetatronGameKit.Tests"]),
        ("tests/DragonSlime.Tests/", ["tests/DragonSlime.Tests"]),

        // The scripts, their shared library, their launchers and the launcher text the export ships are all observed
        // by the scripts' own tests (the launcher parity guard reads every launcher).
        ("tests/Metatron.Scripts.Tests/", ["tests/Metatron.Scripts.Tests"]),
        ("scripts/", ["tests/Metatron.Scripts.Tests"]),
    ];

    /// <summary>
    /// The tests <paramref name="paths"/> can reach. Anything no rule names (the docs, the hooks, the numbered
    /// tutorial samples, the benchmarks) selects nothing: no test project observes it.
    /// </summary>
    public static AffectedSelection Select(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        var shared = new List<string>();
        var projects = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var raw in paths)
        {
            var path = raw.Replace('\\', '/');
            if (IsSharedBuildInput(path))
            {
                shared.Add(path);
                continue;
            }

            foreach (var (prefix, observers) in Rules)
            {
                if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    projects.UnionWith(observers);
                    break;
                }
            }
        }

        return new AffectedSelection(shared, [.. projects]);
    }

    /// <summary>True when <paramref name="path"/> (relative to the root, forward slashes) can change how every project builds.</summary>
    public static bool IsSharedBuildInput(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var name = path[(path.LastIndexOf('/') + 1)..];
        return SharedFileNames.Contains(name, StringComparer.OrdinalIgnoreCase)
            || SharedRootFiles.Contains(path, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Reads the changed paths from git, says which outcome it took (a silent skip looks exactly like a silent pass),
    /// and runs the selected tests. With <paramref name="noBuild"/> the tests run against the last build, for a caller
    /// that has just built the solution. Returns 0, or the exit code of the first test run that failed.
    /// </summary>
    /// <exception cref="ScriptFailedException">git could not list the changes.</exception>
    public static async Task<int> RunAsync(bool noBuild, CancellationToken cancellationToken = default)
    {
        var changes = await ChangedPaths.ReadAsync(Command.Of("git", "-C", Repo.Root), cancellationToken).ConfigureAwait(false);
        return await RunAsync(changes, noBuild, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs the tests <paramref name="changes"/> can reach; see <see cref="RunAsync(bool, CancellationToken)"/>.</summary>
    public static async Task<int> RunAsync(ChangedPathList changes, bool noBuild, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changes);
        if (changes.Source == ChangeSource.None)
        {
            Job.Say("nothing is staged or changed - no tests to run.");
            return ExitCodes.Success;
        }

        var selection = Select(changes.Paths);
        var what = changes.Source == ChangeSource.Staged ? "staged" : "unstaged";
        if (selection.RunsWholeFastSet)
        {
            Job.Say($"a shared build input changed ({string.Join(", ", selection.SharedInputs)}) - running the whole fast set.");
            return await GateSteps.Test(GateSteps.Solution, TestFilters.Fast, noBuild).RunAsync(cancellationToken).ConfigureAwait(false);
        }

        if (selection.Projects.Count == 0)
        {
            Job.Say($"no test project observes the {what} paths - running no tests.");
            Job.Say("(docs and config are verified by reading them back; the full suite runs before a push.)");
            return ExitCodes.Success;
        }

        Job.Say($"testing what the {what} paths reach: {string.Join(", ", selection.Projects)}");
        foreach (var project in selection.Projects)
        {
            var exitCode = await GateSteps.Test(project, TestFilters.Fast, noBuild).RunAsync(cancellationToken).ConfigureAwait(false);
            if (exitCode != ExitCodes.Success)
            {
                return exitCode;
            }
        }

        return ExitCodes.Success;
    }
}
