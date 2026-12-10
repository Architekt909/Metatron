namespace Metatron.Scripts;

/// <summary>
/// The dotnet commands the gate jobs share: formatting, building the solution, and running tests. Each job that runs
/// one of these steps (format, build, test, test-affected, pre-commit, check) builds its command here, so the steps
/// cannot drift apart between the job a contributor runs by hand and the one a hook runs.
/// </summary>
/// <remarks>
/// Every command runs in the repository root and names its target relative to it. The operating system resolves the
/// child's working directory to its physical path, so MSBuild sees one spelling of every path even when the clone
/// sits under a symbolic link (on macOS, <c>/tmp</c> is a link to <c>/private/tmp</c>). A logical path that differs
/// from the physical one stops the root <c>.editorconfig</c> analyzer settings from applying, and the strict build
/// then fails on warnings the repository has switched off.
/// </remarks>
public static class GateSteps
{
    /// <summary>The solution file, relative to the repository root.</summary>
    public const string Solution = "Metatron.slnx";

    /// <summary>
    /// <c>dotnet format</c> over the solution. With <paramref name="verifyOnly"/> it changes nothing and exits
    /// non-zero when any file is not formatted.
    /// </summary>
    public static Command Format(bool verifyOnly)
    {
        var format = Dotnet("format", Solution);
        return verifyOnly ? format.With("--verify-no-changes") : format;
    }

    /// <summary>
    /// <c>dotnet format</c>'s whitespace pass over the script jobs, <paramref name="jobFiles"/> (paths relative to the
    /// root). The jobs are file-based apps, not projects in the solution, so the solution-wide pass never reaches them;
    /// folder mode formats the named files by the repository's .editorconfig. Their code-style rules are enforced when
    /// they compile, by the strict profile's EnforceCodeStyleInBuild.
    /// </summary>
    public static Command FormatScriptJobs(IReadOnlyList<string> jobFiles, bool verifyOnly)
    {
        ArgumentNullException.ThrowIfNull(jobFiles);
        if (jobFiles.Count == 0)
        {
            // An empty --include would format every file under the folder instead of none.
            throw new ArgumentException("name at least one job file", nameof(jobFiles));
        }

        var format = Dotnet(["format", "whitespace", ".", "--folder", "--include", .. jobFiles]);
        return verifyOnly ? format.With("--verify-no-changes") : format;
    }

    /// <summary>
    /// Both format passes, the solution and then the script jobs, as one step. Returns 0 when both pass, otherwise the
    /// first failing pass's exit code; a failing solution pass stops before the jobs are touched.
    /// </summary>
    public static async Task<int> FormatAllAsync(bool verifyOnly)
    {
        var solution = await Format(verifyOnly).RunAsync().ConfigureAwait(false);
        if (solution != ExitCodes.Success)
        {
            return solution;
        }

        var jobs = ScriptJobFiles();
        return jobs.Count == 0 ? ExitCodes.Success : await FormatScriptJobs(jobs, verifyOnly).RunAsync().ConfigureAwait(false);
    }

    /// <summary>Every script job, <c>scripts/*.cs</c>, relative to the root with forward slashes, in a stable order.</summary>
    public static IReadOnlyList<string> ScriptJobFiles() =>
        [.. Directory.EnumerateFiles(Path.Combine(Repo.Root, "scripts"), "*.cs")
            .Select(path => Path.GetRelativePath(Repo.Root, path).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)];

    /// <summary><c>dotnet build</c> of the whole solution. In the strict projects a warning is an error.</summary>
    public static Command BuildSolution() => Dotnet("build", Solution, "--nologo");

    /// <summary>
    /// <c>dotnet build</c> of one script job (<c>scripts/&lt;job&gt;.cs</c>) into <paramref name="outputDirectory"/>, which
    /// compiles it and the shared library with the scripts' strict settings without running it.
    /// </summary>
    /// <remarks>
    /// The output goes to a folder of the caller's, not to the job's usual build cache: a job can be running while
    /// another is compiled (a push hook's check still running when the next commit is made), and on Windows a running
    /// program's files cannot be overwritten, so building into its cache would fail the compile for no fault in the code.
    /// </remarks>
    public static Command BuildScriptJob(string jobFile, string outputDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobFile);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        return Dotnet("build", jobFile, "--output", outputDirectory, "--nologo");
    }

    /// <summary>
    /// <c>dotnet test</c> of <paramref name="target"/> (the solution, a test project folder or a .csproj, relative to the
    /// root) with <paramref name="filter"/>. With <paramref name="noBuild"/> it runs what the last build produced.
    /// </summary>
    public static Command Test(string target, string filter, bool noBuild = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(filter);
        var test = Dotnet("test", target, "--filter", filter, "--nologo");
        return noBuild ? test.With("--no-build") : test;
    }

    private static Command Dotnet(params IEnumerable<string> arguments) => Command.Of("dotnet", arguments).In(Repo.Root);
}

/// <summary>The test filters the gate jobs run with. Each names one set of tests and is used wherever that set runs.</summary>
public static class TestFilters
{
    /// <summary>
    /// The fast set, run while a change is being made (the commit hook, test-affected, and test). It leaves out the
    /// property and golden suites (<c>Category=Property</c>), the at-scale soaks (<c>Category=Stress</c>), the
    /// out-of-process suite that builds a worker and spawns processes (<c>Category=CrossProcess</c>), and the
    /// fail-closed key-store test, which must run in a process of its own (<c>Category=FailClosed</c>). All but the
    /// soaks and the fail-closed test run in the full suite.
    /// </summary>
    public const string Fast = "Category!=Property&Category!=Stress&Category!=FailClosed&Category!=CrossProcess&Category!=Release";

    /// <summary>
    /// The full suite, run before a push: everything except the soaks, which are about endurance rather than
    /// correctness, the fail-closed test, which points D-Bus at a dead address and would disturb the tests beside it,
    /// and the tests measured too slow for the two-minute suite (<c>Category=Release</c>), which run at a release.
    /// </summary>
    public const string Full = "Category!=Stress&Category!=FailClosed&Category!=Release";

    /// <summary>The tests that exercise a Windows-only branch (DPAPI, the Windows key store, Windows file handles).</summary>
    public const string WindowsOnly = "Platform=Windows";
}
