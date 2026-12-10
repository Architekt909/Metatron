namespace Metatron.Scripts;

/// <summary>Where a list of changed paths came from.</summary>
public enum ChangeSource
{
    /// <summary>Nothing is staged and nothing is changed in the working tree.</summary>
    None,

    /// <summary>The paths the next commit will contain.</summary>
    Staged,

    /// <summary>Nothing was staged, so the working tree's unstaged changes were used (a hand run in the middle of an edit).</summary>
    Unstaged,
}

/// <summary>The repository-relative paths a change touches, with forward slashes, and where they came from.</summary>
/// <param name="Source">Whether the paths are staged or unstaged changes.</param>
/// <param name="Paths">Every touched path, in git's order.</param>
public sealed record ChangedPathList(ChangeSource Source, IReadOnlyList<string> Paths);

/// <summary>
/// Reads the paths a change touches from git. Added, modified, deleted and renamed files all count, and a rename counts
/// both its old and its new path: deleting a source file, or moving one out of a project, changes what that project's
/// tests can observe just as editing it does.
/// </summary>
public static class ChangedPaths
{
    /// <summary>
    /// The staged paths, or, when nothing is staged, the unstaged ones. <paramref name="git"/> is the git command to
    /// run, already pointed at the repository (<c>git -C &lt;root&gt;</c>); the caller decides its environment.
    /// </summary>
    /// <exception cref="ScriptFailedException">git failed. The message carries git's own explanation and the exit code is git's.</exception>
    public static async Task<ChangedPathList> ReadAsync(Command git, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(git);

        var staged = await ListAsync(git, cached: true, cancellationToken).ConfigureAwait(false);
        if (staged.Count > 0)
        {
            return new ChangedPathList(ChangeSource.Staged, staged);
        }

        var unstaged = await ListAsync(git, cached: false, cancellationToken).ConfigureAwait(false);
        return unstaged.Count > 0
            ? new ChangedPathList(ChangeSource.Unstaged, unstaged)
            : new ChangedPathList(ChangeSource.None, []);
    }

    /// <summary>
    /// Splits the output of <c>git diff --name-only -z</c> into paths. <c>-z</c> ends each path with a NUL and never
    /// quotes it, so a path with spaces, quotes or non-ASCII characters arrives exactly as it is in the tree.
    /// </summary>
    public static IReadOnlyList<string> ParseNulSeparated(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        return [.. output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Replace('\\', '/'))];
    }

    // --no-renames reports a rename as a deletion of the old path and an addition of the new one, so --name-only lists
    // both; with rename detection on, it would list only the new path. No --diff-filter, so deletions are included.
    private static async Task<IReadOnlyList<string>> ListAsync(Command git, bool cached, CancellationToken cancellationToken)
    {
        var diff = git.With("diff");
        if (cached)
        {
            diff = diff.With("--cached");
        }

        var result = await diff.With("--name-only", "--no-renames", "-z").CaptureAsync(cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            var what = cached ? "the staged changes" : "the unstaged changes";
            var reason = result.StandardError.Trim();
            throw new ScriptFailedException(
                $"git could not list {what} (exit {result.ExitCode}): {(reason.Length > 0 ? reason : "it gave no reason")}",
                result.ExitCode);
        }

        return ParseNulSeparated(result.StandardOutput);
    }
}
