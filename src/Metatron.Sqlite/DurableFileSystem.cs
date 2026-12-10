using System.Runtime.InteropServices;

namespace Metatron.Sqlite;

/// <summary>
/// Makes a directory entry durable after a file create or atomic rename (Metatron ADR-0029). Flushing a file's
/// contents (<c>FileStream.Flush(flushToDisk: true)</c>) does not guarantee the directory entry that names it has
/// reached stable storage — POSIX <c>fsync(2)</c> is explicit that an additional fsync on the parent directory's
/// descriptor is required. Without it, a power loss after a durability ack can lose a freshly-created file's
/// entry (an orphaned/unreferenced replication generation, or a key file that "exists" but is unlinked) while
/// the higher layer already reported the write durable. Built on that, it also publishes and creates files
/// atomically without clobbering an existing one (<see cref="PublishNoClobber"/>, <see cref="CreateNoClobber(string, ReadOnlySpan{byte})"/>).
/// </summary>
internal static partial class DurableFileSystem
{
    /// <summary>
    /// Fsyncs the directory at <paramref name="directoryPath"/> so a just-created or just-renamed entry within it
    /// survives a power loss. Throws <see cref="IOException"/> if the sync cannot be made — fail closed, never
    /// silent, so the caller does not advance a durability watermark over a write that is not yet crash-durable.
    /// </summary>
    internal static void SyncDirectoryEntry(string directoryPath)
    {
        // Windows: a documented no-op. NTFS journals directory-entry metadata (create/rename), and
        // FlushFileBuffers has no directory-handle durability contract — it requires a generic-write handle a
        // directory handle cannot carry (MS Learn: FlushFileBuffers / CreateFileW FILE_FLAG_BACKUP_SEMANTICS).
        // The per-file Flush(flushToDisk: true) already at each call site issues FlushFileBuffers on the file;
        // the entry survives a crash via the filesystem journal. (Same OperatingSystem.IsWindows guard idiom the
        // key/network code uses.)
        if (OperatingSystem.IsWindows())
            return;

        SyncDirectoryEntryPosix(directoryPath);
    }

    /// <summary>
    /// Creates the directory at <paramref name="directoryPath"/> with any missing parents, then fsyncs the parent of each
    /// folder this call found missing, top first (<see cref="SyncDirectoryEntry"/>), so each new folder's entry survives
    /// a power loss. A directory that already exists is not synced. On POSIX the nearest existing ancestor is opened
    /// first: when it cannot be opened, this throws <see cref="IOException"/> and creates nothing. When a sync fails, the
    /// folders this call created are removed, deepest first, before it throws, so a retry creates and syncs them again;
    /// when a removal fails, the error names the folder left behind.
    /// </summary>
    internal static void CreateDirectoryDurably(string directoryPath) => CreateDirectoryDurably(directoryPath, SyncDirectoryEntry);

    /// <summary>
    /// A fresh name beside <paramref name="path"/>, <c>{path}.{random}.tmp</c>, to write a file under before it is renamed
    /// onto <paramref name="path"/>. The same folder keeps the rename on one volume, where it is one atomic step. The random
    /// part comes from <see cref="Path.GetRandomFileName"/> on every call.
    /// </summary>
    internal static string TempSiblingPath(string path) => path + "." + Path.GetRandomFileName() + ".tmp";

    /// <summary>
    /// Renames <paramref name="source"/> onto <paramref name="destination"/>, replacing a file already there. On Windows the
    /// new name is on stable storage when this returns: <c>File.Move</c> calls MoveFileExW without MOVEFILE_WRITE_THROUGH,
    /// so its rename can still sit in the cache when it returns, and <see cref="SyncDirectoryEntry"/> is a no-op there, so a
    /// power loss could keep the bytes under the temp name only. With MOVEFILE_WRITE_THROUGH the call returns only once the
    /// rename is flushed to disk (MS Learn, MoveFileExW). Elsewhere it is <c>File.Move</c> with overwrite (rename(2)), and
    /// the caller makes the entry durable with <see cref="SyncDirectoryEntry"/> on the folder.
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">Windows refused access to either name.</exception>
    /// <exception cref="IOException">The rename failed for any other reason.</exception>
    internal static void ReplaceDurably(string source, string destination)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.Move(source, destination, overwrite: true);
            return;
        }

        if (MoveFileEx(LongPathForWindows(source), LongPathForWindows(destination), MoveFileReplaceExisting | MoveFileWriteThrough))
            return;

        var error = Marshal.GetLastPInvokeError();
        var message = $"Could not rename '{source}' to '{destination}': {Marshal.GetPInvokeErrorMessage(error)}";
        if (error == ErrorAccessDenied)
            throw new UnauthorizedAccessException(message);
        throw new IOException(message, HResultFromWin32(error));
    }

    // MoveFileExW flags (winbase.h): replace an existing destination; return only after the move is flushed to disk.
    private const uint MoveFileReplaceExisting = 0x1;
    private const uint MoveFileWriteThrough = 0x8;

    // ERROR_ACCESS_DENIED (winerror.h).
    private const int ErrorAccessDenied = 5;

    // HRESULT_FROM_WIN32: the facility-Win32 failure code .NET's own IOExceptions carry for a Win32 error.
    private static int HResultFromWin32(int error) => error <= 0 ? error : unchecked((int)(0x80070000u | (uint)error));

    // The full path, with the \\?\ prefix (\\?\UNC\ for a share) when it reaches MAX_PATH (260 characters), as .NET adds
    // before its own Win32 file calls, so a long path the rest of the store opens can also be renamed. A path that already
    // starts with \\?\ or \\.\ is passed as it is.
    private static string LongPathForWindows(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.Length < 260 || full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal))
            return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    /// <summary>
    /// <see cref="CreateDirectoryDurably(string)"/> with the parent sync supplied by the caller:
    /// <paramref name="syncDirectory"/> gets each parent to sync, top first, and signals a failed sync with an
    /// <see cref="IOException"/>.
    /// </summary>
    internal static void CreateDirectoryDurably(string directoryPath, Action<string> syncDirectory)
    {
        // Walk up from the target to the nearest folder that exists. A stack holds the missing ones, so it enumerates them
        // top first: a folder's entry reaches stable storage in its parent before the entry of the folder below it.
        var missing = new Stack<string>();
        for (var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
             folder is not null && !Directory.Exists(folder);
             folder = Path.GetDirectoryName(folder))
        {
            missing.Push(folder);
        }

        if (missing.Count == 0)
            return;

        // POSIX: the sync opens each parent for reading. A parent that grants write and search but not read (mode 0300)
        // lets mkdir succeed and that open fail, so the nearest existing ancestor is opened before anything is created.
        var existingAncestor = Path.GetDirectoryName(missing.Peek());
        if (!OperatingSystem.IsWindows() && existingAncestor is not null)
        {
            _ = Posix.Close(OpenDirectoryToSync(
                existingAncestor, "directory", "a folder made in it could not be made durable and none was created."));
        }

        Directory.CreateDirectory(directoryPath);
        foreach (var folder in missing)
        {
            try
            {
                syncDirectory(Path.GetDirectoryName(folder)!);
            }
            catch (IOException ex)
            {
                RemoveCreatedFolders(missing, folder, ex);
                throw new IOException(
                    $"Could not make the new folder '{folder}' durable in its parent: {ex.Message} The folders this call "
                    + "created were removed again. Retry; if it keeps failing, check the device.", ex);
            }
        }
    }

    // Undoes a creation whose sync failed, deepest folder first, so a retry finds them missing and syncs them again. The
    // delete is not recursive: it refuses a folder that is no longer empty, so a key another process put there is never
    // removed. A folder already gone is what the undo wants.
    private static void RemoveCreatedFolders(Stack<string> created, string unsynced, IOException syncFailure)
    {
        foreach (var folder in created.Reverse())
        {
            try
            {
                Directory.Delete(folder, recursive: false);
            }
            catch (DirectoryNotFoundException)
            {
                // Removed already: the undo holds for this folder.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException(
                    $"Could not make the new folder '{unsynced}' durable in its parent ({syncFailure.Message}), and the "
                    + $"folder '{folder}' could not be removed again: {ex.Message} A later call would skip its sync, so "
                    + "remove it, check the device and the parent folder's permissions, then retry.", ex);
            }
        }
    }

    // POSIX: open the directory read-only, fsync the descriptor, close it. open()/fsync() may return EINTR — retry
    // those; close() is issued exactly once (on Linux the descriptor is released even when close returns EINTR, so
    // a retry could fsync/close an unrelated reused fd). errno is surfaced as a stable integer (never a localized
    // OS string) via the analyzer-clean Marshal.GetLastPInvokeError().
    private static void SyncDirectoryEntryPosix(string directoryPath)
    {
        var fd = Posix.RetryOnEintr(() => Posix.Open(directoryPath, Posix.ORdOnly | Posix.ODirectory));
        if (fd < 0)
        {
            throw new IOException(
                $"Could not open directory '{directoryPath}' to fsync its entry (errno {Marshal.GetLastPInvokeError()}): "
                + "a freshly created or renamed file there may not be crash-durable yet.");
        }

        try
        {
            var result = Posix.RetryOnEintr(() => Fsync(fd));
            if (result < 0)
            {
                throw new IOException(
                    $"Could not fsync directory '{directoryPath}' (errno {Marshal.GetLastPInvokeError()}): the file's "
                    + "contents were flushed but its directory entry may not survive a power loss: the write is not "
                    + "yet crash-durable.");
            }
        }
        finally
        {
            // Best-effort: a close failure after a successful fsync does not undo the durability we just achieved.
            _ = Posix.Close(fd);
        }
    }

    /// <summary>
    /// Publishes <paramref name="tempPath"/> to <paramref name="finalPath"/> atomically and without clobbering an
    /// existing final (Metatron ADR-0079). Returns <see cref="PublishOutcome.Created"/> when this call created the name,
    /// and <see cref="PublishOutcome.AlreadyExisted"/> when the name already existed, leaving the existing file untouched.
    /// Any other failure throws. This is deliberately not <c>File.Move(overwrite:false)</c> on Unix: .NET implements
    /// that as a non-atomic LStat-then-<c>rename(2)</c>, and POSIX <c>rename</c> silently replaces the destination. The
    /// new entry is not yet crash-durable: the parent directory still needs an fsync.
    /// </summary>
    internal static PublishOutcome PublishNoClobber(string tempPath, string finalPath)
    {
        // Windows: File.Move maps to MoveFileEx without MOVEFILE_REPLACE_EXISTING, an atomic rename that fails if the
        // destination exists. Only its two "name exists" errors mean that; any other IOException (a sharing violation, a
        // destination pending deletion, a failed device) propagates.
        if (OperatingSystem.IsWindows())
        {
            try
            {
                File.Move(tempPath, finalPath);
                return PublishOutcome.Created;
            }
            catch (IOException ex) when (IsNameTaken(ex))
            {
                return PublishOutcome.AlreadyExisted;
            }
        }

        return PublishNoClobberPosix(tempPath, finalPath);
    }

    /// <summary>
    /// True when <paramref name="exception"/> is the operating system's report that the name it was asked to create
    /// already exists: on Windows its HResult is <see cref="ErrorFileExistsHResult"/> or
    /// <see cref="ErrorAlreadyExistsHResult"/>; on Linux and macOS .NET sets the HResult to the errno, and it is
    /// <see cref="Posix.Eexist"/>.
    /// </summary>
    internal static bool IsNameTaken(IOException exception) =>
        OperatingSystem.IsWindows()
            ? exception.HResult is ErrorFileExistsHResult or ErrorAlreadyExistsHResult
            : exception.HResult == Posix.Eexist;

    // HRESULT_FROM_WIN32(ERROR_FILE_EXISTS = 80) and HRESULT_FROM_WIN32(ERROR_ALREADY_EXISTS = 183): the IOException.HResult
    // values .NET gives a File.Move whose destination exists.
    internal const int ErrorFileExistsHResult = unchecked((int)0x80070050);
    internal const int ErrorAlreadyExistsHResult = unchecked((int)0x800700B7);

    // POSIX: link(2) creates finalPath as a hard link to tempPath. Unlike rename(2) it is atomic AND fails with EEXIST if
    // finalPath already exists, the exact no-clobber semantics rename cannot give. Retry EINTR. EEXIST is the only errno
    // that means the name exists; any other (ENOSPC, EACCES, EPERM, EXDEV, EROFS, ENOENT) throws, because no file is
    // published on an uncertain filesystem state. On success the temp name is removed best-effort: the content is now
    // referenced by finalPath (same inode), so a leftover temp is a random-named sibling holding a copy of the content.
    private static PublishOutcome PublishNoClobberPosix(string tempPath, string finalPath)
    {
        var result = Posix.RetryOnEintr(() => Link(tempPath, finalPath));
        if (result < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            return errno == Posix.Eexist
                ? PublishOutcome.AlreadyExisted
                : throw new IOException($"Could not atomically publish '{finalPath}' (errno {errno}): the file system could not create the entry, so the file is not published.");
        }

        FileCleanup.TryDelete(tempPath);
        return PublishOutcome.Created;
    }

    /// <summary>
    /// Creates <paramref name="finalPath"/> holding exactly <paramref name="content"/>, durably, atomically, and only if
    /// no file exists there yet (Metatron ADR-0079). Returns <see cref="PublishOutcome.Created"/> or
    /// <see cref="PublishOutcome.AlreadyExisted"/> only after the parent directory's fsync succeeded (POSIX), so the entry
    /// this call made or found survives a power loss. Throws <see cref="IOException"/> when the parent directory cannot be
    /// opened (nothing is written), when any step fails, or when the directory fsync fails; after a failed fsync an entry
    /// this call created is removed before the throw, or the error names it and says it was not handed back.
    /// </summary>
    internal static PublishOutcome CreateNoClobber(string finalPath, ReadOnlySpan<byte> content) =>
        CreateNoClobber(finalPath, content, Fsync);

    /// <summary>
    /// <see cref="CreateNoClobber(string, ReadOnlySpan{byte})"/> with the directory fsync supplied by the caller:
    /// <paramref name="fsyncDirectory"/> gets the open directory descriptor and returns <c>fsync</c>'s result, setting the
    /// last P/Invoke error on failure. It is called once after the publish, on POSIX only.
    /// </summary>
    internal static PublishOutcome CreateNoClobber(string finalPath, ReadOnlySpan<byte> content, Func<int, int> fsyncDirectory)
    {
        var directoryPath = Path.GetDirectoryName(Path.GetFullPath(finalPath))!;

        // POSIX: open the directory BEFORE anything is written. A directory this user cannot open for reading could never
        // be fsynced, so refusing here publishes nothing that a reader could take and then lose.
        // Windows needs no descriptor: SyncDirectoryEntry is a documented no-op there.
        var directoryFd = OperatingSystem.IsWindows()
            ? -1
            : OpenDirectoryToSync(directoryPath, "key directory", "a new key could not be made durable there and none was created.");
        var tempPath = TempSiblingPath(finalPath);
        try
        {
            WriteFlushed(tempPath, content);
            var outcome = PublishNoClobber(tempPath, finalPath);
            if (directoryFd >= 0)
                SyncPublishedEntry(directoryFd, directoryPath, finalPath, outcome, fsyncDirectory);

            return outcome;
        }
        finally
        {
            // After a Created publish on POSIX the temp name is already gone; after AlreadyExisted or a failure it is
            // still there. Either way the content it holds is not a published key.
            FileCleanup.TryDelete(tempPath);
            if (directoryFd >= 0)
                _ = Posix.Close(directoryFd);
        }
    }

    // Opens the directory read-only with close-on-exec, so a child process never inherits the descriptor. A failure
    // names the directory by its role and says what the refusal means for the caller.
    private static int OpenDirectoryToSync(string directoryPath, string role, string refusalMeans)
    {
        var fd = Posix.RetryOnEintr(() => Posix.Open(directoryPath, Posix.ORdOnly | Posix.ODirectory | Posix.OCloexec));
        if (fd >= 0)
            return fd;

        var errno = Marshal.GetLastPInvokeError();
        throw new IOException(
            $"Could not open the {role} '{directoryPath}': {Posix.DescribeErrno(errno)}, so {refusalMeans}"
            + (Posix.IsPermissionDenied(errno) ? " The directory needs read and search permission for this user." : ""));
    }

    // Writes the content to a new file and flushes it to stable storage. Owner-only on Unix (read and write for the user),
    // which the publish preserves, because the content is key material. UnixCreateMode must stay unset on Windows
    // (setting it throws).
    private static void WriteFlushed(string path, ReadOnlySpan<byte> content)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        using var stream = new FileStream(path, options);
        stream.Write(content);
        stream.Flush(flushToDisk: true);
    }

    // Fsyncs the directory that holds the published entry. A failure after AlreadyExisted leaves the other creator's file
    // alone. A failure after Created removes this call's entry; if the removal fails too, the error names the file. A
    // caller that read this entry before the removal, a race loser that got AlreadyExisted included, keeps a key whose
    // file is then gone: an accepted residual (ADR-0118). The errno is read straight after the fsync, before any other
    // call can overwrite it.
    private static void SyncPublishedEntry(
        int directoryFd, string directoryPath, string finalPath, PublishOutcome outcome, Func<int, int> fsyncDirectory)
    {
        if (Posix.RetryOnEintr(() => fsyncDirectory(directoryFd)) >= 0)
            return;

        var errno = Marshal.GetLastPInvokeError();
        if (outcome == PublishOutcome.AlreadyExisted)
        {
            throw new IOException(
                $"Could not fsync the key directory '{directoryPath}' (errno {errno}): the key file '{finalPath}' another "
                + "caller created might not survive a power loss yet, so it was not read. Retry.");
        }

        try
        {
            File.Delete(finalPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException(
                $"Could not fsync the key directory '{directoryPath}' (errno {errno}) after creating '{finalPath}', and the "
                + "file could not be removed again. The key in it was not handed back by this call; its entry might not "
                + "survive a power loss. Check the device and the directory's permissions, then retry.", ex);
        }

        throw new IOException(
            $"Could not fsync the key directory '{directoryPath}' (errno {errno}) after creating '{finalPath}': its entry "
            + "might not survive a power loss, so the file was removed and no key was handed back. Retry; if it keeps "
            + "failing, check the device.");
    }

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileEx(string existingFileName, string newFileName, uint flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int Fsync(int fd);

    [LibraryImport("libc", EntryPoint = "link", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Link(string oldpath, string newpath);
}
