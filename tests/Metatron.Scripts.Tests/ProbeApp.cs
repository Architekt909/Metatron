namespace Metatron.Scripts.Tests;

/// <summary>
/// A throwaway folder outside the repository holding small file-based C# programs a test writes and runs as a child,
/// such as one that prints an environment variable. Outside the repository, no Directory.Build.props applies, so each
/// builds with the SDK's defaults. The folder is removed on dispose.
/// </summary>
internal sealed class ProbeApp : IDisposable
{
    private ProbeApp(string folder) => Folder = folder;

    public string Folder { get; }

    public static ProbeApp Create() => new(Directory.CreateTempSubdirectory("metatron-scripts-probe-").FullName);

    /// <summary>Writes <c>&lt;name&gt;.cs</c> with <paramref name="body"/> as its top-level statements and returns its path.</summary>
    public string Write(string name, string body)
    {
        var path = Path.Combine(Folder, name + ".cs");
        File.WriteAllText(path, body);
        return path;
    }

    /// <summary>A program that prints the named variable's value, or <c>&lt;unset&gt;</c> when it is not set.</summary>
    public string EnvironmentPrinter() =>
        Write("printenv", "Console.Write(Environment.GetEnvironmentVariable(args[0]) ?? \"<unset>\");\n");

    public void Dispose()
    {
        try
        {
            Directory.Delete(Folder, recursive: true);
        }
        catch (IOException)
        {
            // A child that has not released a file yet; the folder is left in the temp root.
        }
        catch (UnauthorizedAccessException)
        {
            // As above.
        }
    }

    /// <summary>The first copy of <paramref name="program"/> on this process's PATH, or null when it is not installed.</summary>
    public static string? FindOnPath(string program)
    {
        var copies = FindAllOnPath(program);
        return copies.Count > 0 ? copies[0] : null;
    }

    /// <summary>Every copy of <paramref name="program"/> on this process's PATH, in PATH order, each once.</summary>
    /// <remarks>
    /// Each folder is tried with the extensions PATHEXT names, where it is set (Windows), and then with the bare name.
    /// Reading the variable rather than asking which operating system this is keeps one code path that every machine
    /// runs.
    /// </remarks>
    public static IReadOnlyList<string> FindAllOnPath(string program)
    {
        var extensions = (Environment.GetEnvironmentVariable("PATHEXT") ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Append(string.Empty)
            .ToArray();
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        return path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(folder => extensions.Select(extension => Path.Combine(folder, program + extension)))
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
