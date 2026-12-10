namespace Metatron.Scripts;

/// <summary>
/// Which script jobs (<c>scripts/&lt;job&gt;.cs</c>) a change needs compiled. A job is not a project in the solution, so
/// building the solution never compiles it; without this, a job that no longer compiles would be found only by the next
/// person who runs it.
/// </summary>
public static class ScriptJobs
{
    private const string ScriptsFolder = "scripts/";
    private const string LibraryFolder = "scripts/Metatron.Scripts/";
    private const string ScriptsBuildProps = "scripts/Directory.Build.props";

    /// <summary>
    /// The jobs to compile, as paths relative to the root, in ordinal order. A change to a job compiles that job. A
    /// change to the shared library, to the scripts' build settings or to any shared build input can break every job,
    /// so it compiles all of them. <paramref name="jobs"/> is every job file that exists now (a deleted job cannot be
    /// compiled), and <paramref name="except"/> is one to leave out: the job doing the asking, which the running
    /// <c>dotnet run</c> has already compiled from the same source.
    /// </summary>
    public static IReadOnlyList<string> ToCompile(IEnumerable<string> changedPaths, IEnumerable<string> jobs, string? except = null)
    {
        ArgumentNullException.ThrowIfNull(changedPaths);
        ArgumentNullException.ThrowIfNull(jobs);

        var existing = new SortedSet<string>(jobs.Select(j => j.Replace('\\', '/')), StringComparer.Ordinal);
        if (except is not null)
        {
            existing.Remove(except);
        }

        var changed = changedPaths.Select(p => p.Replace('\\', '/')).ToList();
        if (changed.Exists(ReachesEveryJob))
        {
            return [.. existing];
        }

        return [.. existing.Where(job => changed.Contains(job, StringComparer.OrdinalIgnoreCase))];
    }

    /// <summary>Every job file under <paramref name="scriptsFolder"/>, as <c>scripts/&lt;job&gt;.cs</c>, in ordinal order.</summary>
    public static IReadOnlyList<string> All(string scriptsFolder)
    {
        ArgumentNullException.ThrowIfNull(scriptsFolder);
        return [.. Directory.EnumerateFiles(scriptsFolder, "*.cs", SearchOption.TopDirectoryOnly)
            .Select(f => ScriptsFolder + Path.GetFileName(f))
            .Order(StringComparer.Ordinal)];
    }

    private static bool ReachesEveryJob(string path) =>
        path.StartsWith(LibraryFolder, StringComparison.OrdinalIgnoreCase)
        || string.Equals(path, ScriptsBuildProps, StringComparison.OrdinalIgnoreCase)
        || AffectedTests.IsSharedBuildInput(path);
}
