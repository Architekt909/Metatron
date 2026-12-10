namespace Metatron.Sqlite;

// Where a database is on disk, for the code that reaches its files with no connection open. It answers:
// - the name SQLite gives the database it opens for a data source, and so the name of its -wal, -shm and -journal.
//   SQLite's Unix layer resolves every symbolic link in the path (os_unix.c, unixFullPathname); its Windows layer keeps
//   the full path as spelled (os_win.c, winFullPathname).
// - the real file: the file a rename onto the data source must replace, with every link resolved on every OS. A rename
//   onto a link replaces the link itself (rename(2)), and File.Replace onto a Windows file link throws.
// - whether a -wal or rollback journal holds writes that an open by SQLite's name does not read.
// A data source that leads to a link to nothing, a loop of links, or a folder this account may not search has no real
// file: it is refused with an InvalidOperationException that names the caller's spelling.
internal static class DatabaseFileLocation
{
    /// <summary>
    /// The name SQLite gives the database it opens for <paramref name="dataSource"/> (on Windows its full path as
    /// spelled, elsewhere the real file), and the real file (see <see cref="RealFile"/>), resolved once.
    /// </summary>
    /// <exception cref="InvalidOperationException">The path does not resolve to a file (see <see cref="RealFile"/>).</exception>
    internal static (string SqliteName, string RealFile) Locate(string dataSource, string operation)
    {
        var realFile = RealFile(dataSource, operation);
        return (OperatingSystem.IsWindows() ? Path.GetFullPath(dataSource) : realFile, realFile);
    }

    /// <summary>
    /// The absolute path of the file <paramref name="dataSource"/> leads to, with no symbolic link left in it: on Linux
    /// and macOS realpath(3) of every part; on Windows the final target of a link at the end of the path. A name with no
    /// entry yet (a new file) keeps its own name, in its folder resolved the same way.
    /// </summary>
    /// <exception cref="InvalidOperationException">The path leads to a link to nothing, a loop of links, or a folder this
    /// account may not search. The message names <paramref name="operation"/> and <paramref name="dataSource"/>.</exception>
    internal static string RealFile(string dataSource, string operation)
    {
        if (OperatingSystem.IsWindows())
            return FinalLinkTarget(Path.GetFullPath(dataSource), dataSource, operation);

        // Made absolute but not normalised: realpath resolves each "..", as SQLite and the kernel do, after the link
        // before it, where Path.GetFullPath would drop the pair as text.
        var absolute = Path.IsPathFullyQualified(dataSource) ? dataSource : Path.Join(Directory.GetCurrentDirectory(), dataSource);
        return RealPath(absolute, dataSource, operation);
    }

    /// <summary>Whether <paramref name="path"/> is a symbolic link; false when it has no entry.</summary>
    /// <exception cref="InvalidOperationException">A part of the path cannot be read.</exception>
    internal static bool IsLink(string path, string dataSource, string operation) =>
        LinkTarget(path, dataSource, operation) is not null;

    // The -wal or rollback journal named after `databasePath` that holds writes, -wal first; null when neither does. The
    // rule is RefuseUnreadWrites': in every journal mode SqliteJournalMode offers, such a sidecar is non-empty only while
    // it holds writes.
    internal static string? SidecarHoldingWrites(string databasePath) =>
        new[] { SqliteSidecar.WalPath(databasePath), SqliteSidecar.RollbackJournalPath(databasePath) }
            .FirstOrDefault(sidecar => new FileInfo(sidecar) is { Exists: true, Length: > 0 });

    // Refuses when a non-empty -wal or rollback journal named after `otherName` is not the one SQLite reads for
    // `sqliteName`: an open by `sqliteName` neither applies its committed frames nor rolls its pages back. In every
    // journal mode SqliteJournalMode offers, such a sidecar is non-empty only while it holds writes. `owner` is the
    // spelling whose open reads it. The sidecar's entry and whether the two sidecars are one file are read with
    // `readEntry`; when either cannot be told, the sidecar's writes may be unread, so it refuses too. Where the entry of
    // `otherName` itself cannot be read, no entry can be, and refusing would stop every call there: the sidecar's
    // presence is then read by its name (File.Exists), which is all such a platform offers.
    internal static void RefuseUnreadWrites(
        string sqliteName, string otherName, string owner, string dataSource, string operation, Func<string, FileEntry> readEntry)
    {
        var entriesReadable = readEntry(otherName).State != FileEntryState.Unreadable;
        foreach (var (sidecar, read) in new[]
        {
            (SqliteSidecar.WalPath(otherName), SqliteSidecar.WalPath(sqliteName)),
            (SqliteSidecar.RollbackJournalPath(otherName), SqliteSidecar.RollbackJournalPath(sqliteName)),
        })
        {
            // The entry is a stat: it needs search permission on the folder, not read permission on the sidecar itself.
            // An entry that cannot be read may hold writes, so it is refused, never taken for an absent sidecar.
            var entry = readEntry(sidecar);
            if (entry.State == FileEntryState.Unreadable && entriesReadable)
                throw UnreadableEntry(sidecar, innerException: null);
            var present = entry.State == FileEntryState.Unreadable ? File.Exists(sidecar) : entry.State == FileEntryState.Present;
            if (!present || LengthOf(sidecar) == 0)
                continue;

            var cause = FileIdentity.Compare(sidecar, read, readEntry) switch
            {
                FileSameness.Same => null,
                FileSameness.Different => $"{operation} found writes in '{sidecar}' that '{dataSource}' does not read.",
                FileSameness.Unknown => $"{operation} found writes in '{sidecar}' and cannot tell whether the source "
                    + $"'{dataSource}' reads them: the file identity of that file or of '{read}', the one the source reads, "
                    + "cannot be read here.",
                _ => throw new InvalidOperationException("FileIdentity.Compare returned a value this switch does not name."),
            };
            if (cause is null)
                continue;

            throw new InvalidOperationException(
                $"{cause} Nothing was changed. Open the ledger once through '{owner}' and dispose the store, so SQLite "
                + $"recovers those writes, then run {operation} again.");
        }

        // The length of a sidecar whose entry was read as present. One that cannot be measured now, because it vanished or
        // its metadata cannot be read, may still hold writes, so it is refused like an entry that cannot be read.
        long LengthOf(string sidecar)
        {
            try
            {
                return new FileInfo(sidecar).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw UnreadableEntry(sidecar, ex);
            }
        }

        InvalidOperationException UnreadableEntry(string sidecar, Exception? innerException) =>
            new($"{operation} cannot read the file entry of '{sidecar}', so it cannot tell whether it holds writes "
                + $"'{dataSource}' does not read. Nothing was changed. Let this account read '{sidecar}', then run {operation} "
                + "again.",
                innerException);
    }

    // Linux and macOS. realpath fails with ENOENT both for a name with no entry and for a link to nothing. The name's
    // folder is resolved first, by the same rule, and a name that is a link there is a link to nothing; any other name
    // keeps its own name in that folder. The recursion climbs one folder per call and stops at the root, which always
    // exists.
    private static string RealPath(string spelled, string dataSource, string operation)
    {
        if (Posix.RealPath(spelled, out var errno) is { } real)
            return real;

        if (errno != Posix.Enoent)
            throw ReasonFor(errno, dataSource, operation);

        var folder = Path.GetDirectoryName(spelled);
        if (folder is null)
            return spelled;

        var inRealFolder = Path.Join(RealPath(folder, dataSource, operation), Path.GetFileName(spelled));
        return IsLink(inRealFolder, dataSource, operation)
            ? throw Refused(dataSource, operation, LeadsToNoFile, GiveTheFile, innerException: null)
            : inRealFolder;
    }

    // Windows. A rename follows a link or junction among the folders of a path, so only a link at the end of the path
    // changes the file it replaces. ResolveLinkTarget follows a chain of links, and a relative target from its link's
    // folder; it returns the final target even when that target does not exist.
    private static string FinalLinkTarget(string spelled, string dataSource, string operation)
    {
        if (!IsLink(spelled, dataSource, operation))
            return spelled;

        FileSystemInfo? final;
        try
        {
            final = File.ResolveLinkTarget(spelled, returnFinalTarget: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Refused(dataSource, operation, "its links form a loop, or one of them cannot be read", GiveTheFile, ex);
        }

        return final is { Exists: true }
            ? final.FullName
            : throw Refused(dataSource, operation, LeadsToNoFile, GiveTheFile, innerException: null);
    }

    // The target the link at `path` records, or null when `path` is not a link or has no entry.
    private static string? LinkTarget(string path, string dataSource, string operation)
    {
        try
        {
            return new FileInfo(path).LinkTarget;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Refused(dataSource, operation, "a part of it cannot be read", advice: null, ex);
        }
    }

    private const string LeadsToNoFile = "it is a symbolic link that leads to no file";

    private const string GiveTheFile = "Give the path of the database file itself, or of a symbolic link that leads to it.";

    private static InvalidOperationException ReasonFor(int errno, string dataSource, string operation)
    {
        if (errno == Posix.Eloop)
        {
            return Refused(dataSource, operation,
                "its symbolic links form a loop, or there are more of them than the system follows", GiveTheFile, null);
        }

        if (errno is Posix.Eacces or Posix.Eperm)
        {
            return Refused(dataSource, operation, "this account may not search a folder on its path",
                "Give this account search permission on each folder of the path.", null);
        }

        return errno == Posix.Enametoolong
            ? Refused(dataSource, operation, "it is longer than the system allows", advice: null, null)
            : Refused(dataSource, operation, $"the system could not resolve it (errno {errno})", advice: null, null);
    }

    private static InvalidOperationException Refused(
        string dataSource, string operation, string reason, string? advice, Exception? innerException) =>
        new($"{operation} cannot use '{dataSource}': it does not resolve to a file, because {reason}. Nothing was changed."
            + (advice is null ? "" : " " + advice),
            innerException);
}
