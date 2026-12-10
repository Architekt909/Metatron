using Metatron.Sqlite;

namespace Metatron.Tool;

// How `export --output` writes to the path it is given.
internal enum OutputKind
{
    // Nothing exists at the path. The export is staged beside it and renamed into place when complete.
    NewFile,

    // An ordinary file: not a link, a device, a pipe or a socket. The export is staged beside it and renamed over it
    // when complete, so the file keeps its old content until then.
    RegularFile,

    // Anything else: a symbolic link or junction (written through, so the link survives), a device such as /dev/null
    // or NUL, a named pipe or a process substitution such as /dev/fd/63. It is opened and written in place. Staging
    // would create a file beside a device (in /dev, as root) and rename it over the device, or replace a link with a
    // regular file.
    Direct,
}

// Decides the OutputKind of an --output path. How each kind is detected:
// - A link: FileSystemInfo.LinkTarget, which is non-null for a symbolic link or a junction and null otherwise
//   (Microsoft Learn, FileSystemInfo.LinkTarget: "Symbolic links and junctions are the types of links this API can
//   resolve"). It reads the link itself, so a dangling link counts too.
// - A Windows named pipe, spelled \\.\pipe\NAME: Classify does not open it to ask what it is, because opening a named
//   pipe connects to it.
// - Otherwise the entry the path reaches, links followed, as Metatron.Sqlite's FileIdentity.Read reports it, because
//   .NET 10 reports no type beyond "directory" and "link" (File.Exists is true for a character device, a FIFO and a
//   socket alike). This includes every other Windows device-namespace path: GetFullPath turns "NUL" into \\.\NUL
//   (measured on .NET 10), which the system reports as a character device, and a \\?\GLOBALROOT\ path can name an
//   ordinary file. A missing entry is a new file, a file is an ordinary file, and a device, pipe or socket is written
//   in place.
internal static class OutputTarget
{
    private const string WindowsDevicePrefix = @"\\.\";
    private const string WindowsVerbatimPrefix = @"\\?\";

    /// <summary>
    /// How the export writes to <paramref name="path"/>, and the entry the path reaches (read with
    /// <paramref name="readEntry"/>, links followed). A Windows named-pipe path is not read: it is written in place, as
    /// an entry of kind Special with no identity.
    /// </summary>
    public static (OutputKind Kind, FileEntry Reached) Classify(string path, Func<string, FileEntry> readEntry)
    {
        if (OperatingSystem.IsWindows() && IsWindowsPipePath(Path.GetFullPath(path)))
            return (OutputKind.Direct, FileEntry.Present(FileKind.Special, id: null));

        var reached = readEntry(path);
        if (new FileInfo(path).LinkTarget is not null)
            return (OutputKind.Direct, reached);

        var kind = reached switch
        {
            { State: FileEntryState.Missing } => OutputKind.NewFile,
            { State: FileEntryState.Present, Kind: FileKind.FileOrDirectory } => OutputKind.RegularFile,
            _ => OutputKind.Direct,
        };
        return (kind, reached);
    }

    // \\.\pipe\NAME and \\?\pipe\NAME, in any case. Every other path in the device namespace (\\.\NUL, \\.\C:\x,
    // \\?\GLOBALROOT\...) is not decided by its spelling.
    private static bool IsWindowsPipePath(string fullPath)
    {
        string rest;
        if (fullPath.StartsWith(WindowsDevicePrefix, StringComparison.Ordinal))
            rest = fullPath[WindowsDevicePrefix.Length..];
        else if (fullPath.StartsWith(WindowsVerbatimPrefix, StringComparison.Ordinal))
            rest = fullPath[WindowsVerbatimPrefix.Length..];
        else
            return false;

        return rest.StartsWith(@"pipe\", StringComparison.OrdinalIgnoreCase);
    }
}
