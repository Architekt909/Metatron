using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Metatron.Sqlite;

// Opens a file for reading without taking a lock that another program's SQLite connection can meet: the one open behind
// FileReadCheck (the store's refused-access check and the inspector's) and the inspector's header peek.
//
// Windows: a FileStream that shares reading, writing and deletion, as SQLite's own handles do. A share mode is not a
// lock there; it is the check ADR-0096 and ADR-0098 rely on, and it is unchanged.
//
// Linux and macOS: a descriptor from open(2), wrapped in a FileStream. .NET emulates FileShare there with flock(2): a
// FileStream opened by path with any share but None takes flock(LOCK_SH | LOCK_NB), and throws "being used by another
// process" on EWOULDBLOCK (SafeFileHandle.Unix.cs, Init and CanLockTheFile, .NET 10). On macOS flock and SQLite's fcntl
// byte-range locks conflict with each other. MEASURED (macOS 26, .NET 10, a rollback-journal database): while a SQLite
// connection held RESERVED, the open failed with that message; while the FileStream was open, a SQLite writer in another
// process, and one in this process, failed with SQLITE_BUSY "database is locked". So the read-only inspector reported a
// writer's ordinary lock as a refused read, and could make that writer's commit fail. On Linux the two kinds of lock are
// independent. A FileStream over an existing handle takes no flock: .NET takes it only when it opens a path itself.
//
// Why not System.IO.DisableFileLocking: that switch is read once per process and turns the flock off for every file the
// process opens, the export's output included, and a library cannot set it for its consumer's process. Why not
// File.OpenHandle: it runs the same Init and takes the same flock.
//
// Closing the descriptor releases every fcntl lock this process holds on the file, SQLite's included (POSIX; ADR-0096).
// That is no change: closing the FileStream this replaces did the same. The store never runs this read on Linux or macOS
// (FileAccessFailure checks Windows only), and the inspector runs it only after its own connection is closed.
internal static class LockFreeRead
{
    /// <summary>
    /// Opens <paramref name="path"/> for reading, sharing it with SQLite's own handles and taking no lock. Throws what a
    /// <see cref="FileStream"/> opened by path throws: <see cref="FileNotFoundException"/> or
    /// <see cref="DirectoryNotFoundException"/> for a file that is not there, <see cref="UnauthorizedAccessException"/>
    /// when this process may not read it or it is a folder, and an <see cref="IOException"/> naming the file and the
    /// system's reason for any other refusal.
    /// </summary>
    /// <param name="path">The file to read.</param>
    /// <param name="bufferSize">The stream's buffer; 0 or 1 reads straight into the caller's buffer.</param>
    /// <param name="options">
    /// The open options on Windows. Elsewhere they are not applied: the one caller that passes any passes
    /// <see cref="FileOptions.SequentialScan"/>, which is only a read-ahead hint there.
    /// </param>
    internal static FileStream Open(string path, int bufferSize, FileOptions options)
    {
        if (OperatingSystem.IsWindows())
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize, options);

        // Resolved first, as FileStream does: a relative path names the same file for open(2) as it does for .NET, every
        // error below names the full path, and an empty path or one holding '\0' (which open(2) would cut short) is
        // refused with the ArgumentException FileStream throws.
        var fullPath = Path.GetFullPath(path);

        // open(2) opens a folder for reading, and read(2) then fails with EISDIR. FileStream refuses a folder at open
        // with UnauthorizedAccessException (Init's fstat check), so this does too. A folder that appears at the path
        // between this check and the open reaches the caller as the read's IOException instead.
        if (Directory.Exists(fullPath))
            throw new UnauthorizedAccessException($"Access to the path '{fullPath}' is denied.");

        // O_CLOEXEC, as .NET's own opens use: a child process started on another thread meanwhile does not inherit it.
        var descriptor = Posix.RetryOnEintr(() => Posix.Open(fullPath, Posix.ORdOnly | Posix.OCloexec));
        if (descriptor < 0)
            throw OpenFailure(fullPath, Marshal.GetLastPInvokeError());

        var handle = new SafeFileHandle(descriptor, ownsHandle: true);
        try
        {
            return new FileStream(handle, FileAccess.Read, bufferSize);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    // The exception FileStream gives for the same errno (Interop.GetExceptionForIoErrno, .NET 10), so every caller
    // classifies a failed open here exactly as it classified one from FileStream: a missing file as missing, a denied
    // one as denied. Any other errno is an IOException carrying the system's own words and the path, with the errno in
    // HResult as .NET sets it; the number never stands alone.
    private static Exception OpenFailure(string fullPath, int errno) => errno switch
    {
        // ENOENT with the folder present means the file is missing; with the folder gone, the path is (as on Windows).
        Posix.Enoent when Directory.Exists(Path.GetDirectoryName(fullPath)) =>
            new FileNotFoundException($"Could not find file '{fullPath}'.", fullPath),
        Posix.Enoent or Posix.Enotdir => new DirectoryNotFoundException($"Could not find a part of the path '{fullPath}'."),
        Posix.Eacces or Posix.Eperm => new UnauthorizedAccessException(
            $"Access to the path '{fullPath}' is denied.", new IOException(Marshal.GetPInvokeErrorMessage(errno), errno)),
        _ when errno == Posix.Enametoolong => new PathTooLongException(
            $"The path '{fullPath}' is too long, or a component of the specified path is too long."),
        _ => new IOException($"{Marshal.GetPInvokeErrorMessage(errno)} : '{fullPath}'", errno),
    };
}
