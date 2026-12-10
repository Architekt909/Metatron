using System.Buffers;

namespace Metatron.Sqlite;

// Reads a file's bytes to learn whether the operating system lets this process read them: the one reader behind the
// store's refused-access check (FileAccessFailure) and the inspector's (Metatron.Tool's FileReadability). Each caller
// decides which files to read and how to word the answer; this type only reads and reports what refused the read.
//
// POSIX: close() of ANY descriptor this process has on a file releases every fcntl lock the process holds on that file,
// SQLite's included (os_unix.c, the "yet more problems with POSIX advisory locks" note, which SQLite's own layer works
// around by deferring the close of its descriptors while another connection holds a lock; sqlite.org/howtocorrupt.html
// section 2.2). Reading a database with this type therefore drops the locks of every SQLite connection in this process
// that has the file open. A caller runs it on Linux or macOS only when it holds no such connection; the store never does.
internal static class FileReadCheck
{
    /// <summary>Read every byte of the file.</summary>
    internal const long WholeFile = long.MaxValue;

    // Windows error codes an IOException carries in the low 16 bits of its HResult when another process holds the file:
    // ERROR_SHARING_VIOLATION (the whole file is open without read sharing) and ERROR_LOCK_VIOLATION (a byte range of it
    // is locked). Matched on Windows only: on other systems the same low bits carry unrelated errno values.
    private const int WindowsSharingViolation = 32;
    private const int WindowsLockViolation = 33;

    // SQLite's own lock bytes in a database file (os.h): PENDING_BYTE at 0x40000000, the first byte past 1 GiB,
    // RESERVED_BYTE after it, then SHARED_SIZE (510) bytes from SHARED_FIRST (PENDING_BYTE + 2), 512 bytes in all. They
    // lie inside the lock-byte page, which SQLite never uses for data (https://sqlite.org/fileformat2.html#the_lock_byte_page),
    // and another SQLite connection may hold them locked, some exclusively, at any moment (os_win.c locks them with
    // LockFileEx), so a read of them would report a lock that says nothing about the data. Only these 512 bytes are
    // skipped: the smallest page is 512 bytes, so the skip never covers a byte of a page that holds data.
    private const long SqliteLockBytesStart = 0x40000000;
    private const long SqliteLockBytesEnd = SqliteLockBytesStart + 512;

    // The read size: large enough that a multi-gigabyte database takes few calls, and pooled, so a check allocates
    // nothing that outlives it.
    private const int ChunkBytes = 1024 * 1024;

    /// <summary>
    /// Reads <paramref name="path"/> from its start, in order, up to <paramref name="byteCount"/> bytes or its end,
    /// stepping over SQLite's 512 lock bytes when <paramref name="skipSqliteLockBytes"/> is set (a database file; never a
    /// write-ahead log or journal, which hold no lock bytes). Returns the <see cref="IOException"/> or
    /// <see cref="UnauthorizedAccessException"/> that refused a read, including a <see cref="FileNotFoundException"/> or
    /// <see cref="DirectoryNotFoundException"/> for a file that is not there; null when every byte read. The cost is one
    /// sequential read of those bytes, paid only on the way to reporting a failure.
    /// </summary>
    internal static Exception? ReadFailure(string path, long byteCount, bool skipSqliteLockBytes)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try
        {
            // Shared as SQLite shares its own handles, and with no lock of its own (LockFreeRead), so the read is refused
            // only by what refuses SQLite too: on Windows a byte-range lock or a handle that shares no reading, and
            // anywhere a permission this process lacks. On Linux and macOS it takes no flock, which on macOS would
            // conflict with another program's SQLite locks. Unbuffered: every byte goes straight into the pooled chunk.
            using var file = LockFreeRead.Open(path, bufferSize: 0, FileOptions.SequentialScan);
            long position = 0;
            while (position < byteCount)
            {
                if (skipSqliteLockBytes && position is >= SqliteLockBytesStart and < SqliteLockBytesEnd)
                {
                    // Seeking past the end of a shorter file is allowed; the next read then returns 0 and ends the loop.
                    position = file.Seek(SqliteLockBytesEnd, SeekOrigin.Begin);
                    continue;
                }

                // A read stops short of the lock bytes, so none of them is ever requested.
                var limit = Math.Min(byteCount - position, buffer.Length);
                if (skipSqliteLockBytes && position < SqliteLockBytesStart)
                    limit = Math.Min(limit, SqliteLockBytesStart - position);

                var read = file.Read(buffer, 0, (int)limit);
                if (read == 0)
                    break;
                position += read;
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>True when the file is not there: a missing file refuses no byte SQLite could have read.</summary>
    internal static bool IsMissing(Exception failure) => failure is FileNotFoundException or DirectoryNotFoundException;

    /// <summary>True on Windows when another handle has locked a byte range of the file (ERROR_LOCK_VIOLATION).</summary>
    internal static bool IsLockViolation(Exception failure) =>
        OperatingSystem.IsWindows() && failure is IOException io && (io.HResult & 0xFFFF) == WindowsLockViolation;

    /// <summary>
    /// True on Windows when another handle has the whole file open and shares no reading (ERROR_SHARING_VIOLATION).
    /// </summary>
    internal static bool IsSharingViolation(Exception failure) =>
        OperatingSystem.IsWindows() && failure is IOException io && (io.HResult & 0xFFFF) == WindowsSharingViolation;
}
