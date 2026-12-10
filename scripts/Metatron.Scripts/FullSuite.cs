using System.Text.RegularExpressions;

namespace Metatron.Scripts;

/// <summary>
/// The full test suite. <c>test-full</c> runs it, and <c>check</c> runs it as its last step, through this one class.
/// </summary>
public static partial class FullSuite
{
    /// <summary>Runs the full suite over the solution and returns the test run's exit code.</summary>
    public static Task<int> RunAsync(CancellationToken cancellationToken = default) =>
        GateSteps.Test(GateSteps.Solution, TestFilters.Full).RunAsync(cancellationToken);

    /// <summary>
    /// Runs only the tests tagged <c>[Trait("Platform", "Windows")]</c>, project by project, in every test project that
    /// has one. Only Windows can exercise those branches; elsewhere they pass by returning early, so this refuses to run
    /// anywhere else. Returns 0, or the first failing run's exit code.
    /// </summary>
    /// <exception cref="ScriptFailedException">Not on Windows (exit 2), or no test project carries the trait (exit 1).</exception>
    public static async Task<int> RunWindowsOnlyAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new ScriptFailedException(
                "--windows-only runs only on Windows: the tests it selects exercise DPAPI, the Windows key store and Windows file handles, and pass here without checking anything.",
                ExitCodes.Usage);
        }

        var projects = WindowsOnlyProjects(Repo.PathTo("tests"));
        if (projects.Count == 0)
        {
            throw new ScriptFailedException("no test project under tests/ has a [Trait(\"Platform\", \"Windows\")] test, so there is nothing to run.");
        }

        Job.Say($"running the Windows-only tests (Platform=Windows) in {string.Join(", ", projects)}");
        var firstFailure = ExitCodes.Success;
        foreach (var project in projects)
        {
            var exitCode = await GateSteps.Test(project, TestFilters.WindowsOnly).RunAsync(cancellationToken).ConfigureAwait(false);
            if (exitCode != ExitCodes.Success && firstFailure == ExitCodes.Success)
            {
                firstFailure = exitCode;
            }
        }

        return firstFailure;
    }

    /// <summary>
    /// The test projects (paths relative to the root, forward slashes, ordinal order) under <paramref name="testsFolder"/>
    /// with at least one source file carrying <c>[Trait("Platform", "Windows")]</c>. Found by reading the sources, so a
    /// new project with a Windows-only test joins the run without anyone listing it.
    /// </summary>
    public static IReadOnlyList<string> WindowsOnlyProjects(string testsFolder)
    {
        ArgumentNullException.ThrowIfNull(testsFolder);
        if (!Directory.Exists(testsFolder))
        {
            return [];
        }

        var root = Path.GetDirectoryName(Path.GetFullPath(testsFolder))!;
        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var project in Directory.EnumerateFiles(testsFolder, "*.csproj", SearchOption.AllDirectories))
        {
            var folder = Path.GetDirectoryName(project)!;
            var sources = Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
                .Where(f => !IsBuildOutput(Path.GetRelativePath(folder, f)));
            if (sources.Any(f => CarriesWindowsTrait(File.ReadAllText(f))))
            {
                found.Add(Path.GetRelativePath(root, project).Replace('\\', '/'));
            }
        }

        return [.. found];
    }

    /// <summary>True when <paramref name="source"/> tags a test <c>[Trait("Platform", "Windows")]</c>, however it is spaced.</summary>
    public static bool CarriesWindowsTrait(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return WindowsTraitPattern().IsMatch(source);
    }

    private static bool IsBuildOutput(string relativePath)
    {
        var first = relativePath.Replace('\\', '/').Split('/')[0];
        return first is "bin" or "obj";
    }

    [GeneratedRegex(@"Trait\(\s*""Platform""\s*,\s*""Windows""\s*\)", RegexOptions.CultureInvariant, TextScan.TimeoutMilliseconds)]
    private static partial Regex WindowsTraitPattern();
}
