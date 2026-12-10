namespace Metatron.Scripts;

/// <summary>Where the repository is, so a script behaves the same whichever folder it is started from.</summary>
public static class Repo
{
    // The file that marks the repository root.
    private const string Marker = "Metatron.slnx";

    private static readonly Lazy<string> RootOfRunningScript = new(() =>
    {
        // A file-based app is told where its own .cs file is; the scripts live one level below the root. Walking up
        // from there, rather than trusting the level, keeps a script working if it moves into a subfolder.
        var scriptDirectory = AppContext.GetData("EntryPointFileDirectoryPath") as string;
        return FindRoot(scriptDirectory ?? System.Environment.CurrentDirectory)
            ?? throw new ScriptFailedException(
                $"could not find the repository root: no folder above '{scriptDirectory ?? System.Environment.CurrentDirectory}' holds {Marker}.");
    });

    /// <summary>The root of the repository the running script belongs to.</summary>
    /// <exception cref="ScriptFailedException">The script is not inside a copy of the repository.</exception>
    public static string Root => RootOfRunningScript.Value;

    /// <summary>A path under the repository root.</summary>
    public static string PathTo(params string[] parts) => Path.Combine([Root, .. parts]);

    /// <summary>The nearest folder at or above <paramref name="start"/> that holds the solution file, or null.</summary>
    public static string? FindRoot(string start)
    {
        for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, Marker)))
            {
                return directory.FullName;
            }
        }

        return null;
    }
}
