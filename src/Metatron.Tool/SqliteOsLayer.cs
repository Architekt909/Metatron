using Metatron.Sqlite;

namespace Metatron.Tool;

// The data source that opens a database through SQLite's own operating-system layer (its VFS: "win32" on Windows,
// "unix" elsewhere, the default each registers, https://sqlite.org/vfs.html), not through the layer SQLite3MultipleCiphers
// puts in front of it. The layer's name, the URI encoding and the rule for a Windows verbatim path are the library's
// (SqliteOsVfs, SqliteCipherPin, WindowsPathSpelling), so the inspector and the store never disagree about them.
//
// Why: SQLite3MultipleCiphers makes its own VFS the default, wrapping the operating system's. For the main database
// file and its write-ahead log that wrapper drops the error of a failed read, except a short read, and hands SQLite
// the page buffer as it was: zeros, or bytes another page left in that memory (sqlite3mc_vfs.c 2.3.3, mcIoRead and
// mcReadWal). SQLite then reports the page as damaged, or reads it as data, which can print rows the file does not
// hold. That happens on every operating system: a byte range another process has locked on Windows, a disk or network
// I/O error anywhere. A database opened without a key needs nothing from the wrapper, so it opens through SQLite's own
// layer, which reports such a read as the I/O error it is. A keyed database needs the wrapper to decrypt, and keeps it.
internal static class SqliteOsLayer
{
    // MAX_PATH: the longest path, in UTF-16 units including the terminating NUL, that the Windows file APIs accept
    // without the \\?\ prefix unless the machine has opted in to long paths.
    private const int WindowsMaxPath = 260;

    /// <summary>
    /// A SQLite filename URI for <paramref name="dbPath"/> that names SQLite's own VFS; or the path unchanged when it
    /// has no URI spelling (a Windows device path, or a verbatim path only its verbatim spelling reaches), in which
    /// case SQLite opens it through the default VFS. Throws a <see cref="CliError"/> (exit 2) for a Windows verbatim
    /// path that SQLite would open as a different file.
    /// </summary>
    public static string DataSource(string dbPath)
    {
        var fullPath = Path.GetFullPath(dbPath);
        if (!OperatingSystem.IsWindows())
            return FileUri(fullPath);

        // A drive or UNC path is already in its ordinary spelling (GetFullPath normalised it); a device path (\\.\...)
        // names the device namespace, which can hold a volume, a pipe or a physical disk rather than a file on a drive,
        // so it has no file: URI spelling and SQLite receives it unchanged, on the default VFS.
        if (fullPath.StartsWith(WindowsPathSpelling.DevicePrefix, StringComparison.Ordinal))
            return dbPath;
        if (!fullPath.StartsWith(WindowsPathSpelling.VerbatimPrefix, StringComparison.Ordinal))
            return FileUri(fullPath);

        // A verbatim path to a drive or a share names exactly the file its ordinary spelling names, when Windows'
        // normalisation leaves that spelling unchanged. Any other verbatim path (a volume by GUID, \\?\Volume{...}\)
        // is a device-namespace path like the above.
        if (WindowsPathSpelling.OrdinarySpelling(fullPath) is not { } plain)
            return dbPath;

        // SQLite reads a verbatim path the way Windows normalises an ordinary one, on either layer, and would open
        // another file. Reading a file the path does not name is worse than reading none, so such a path is refused.
        if (WindowsPathSpelling.OtherFileSqliteWouldOpen(fullPath) is { } otherFile)
        {
            throw new CliError(ExitCode.Failure,
                $"metatron: cannot open '{dbPath}': SQLite would open it as '{otherFile}', which is a different file. "
                + "Copy the database to a path that Windows does not change (no folder or file name that ends in a dot or "
                + "a space, and no '.' or '..' folder), and inspect the copy.");
        }

        // The ordinary spelling fits the Windows file APIs only below MAX_PATH; a longer path keeps its verbatim
        // spelling, which reaches it, on the default VFS.
        return plain.Length < WindowsMaxPath ? FileUri(plain) : dbPath;
    }

    // A SQLite filename URI for the absolute path (the library's encoding, with the empty authority a UNC path needs),
    // then the query naming the VFS.
    private static string FileUri(string fullPath) => $"{SqliteCipherPin.FileUri(fullPath)}?vfs={SqliteOsVfs.Name}";
}
