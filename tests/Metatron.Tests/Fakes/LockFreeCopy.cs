
namespace Metatron.Tests.Fakes;

/// <summary>
/// Copies a file that an open SQLite connection in this process still holds, without taking a lock that conflicts
/// with SQLite's.
/// <para>Windows: a <see cref="FileStream"/> that shares reading and writing, as SQLite's own handle does. Sharing is
/// not a lock there, and SQLite's byte-range locks lie in the lock-byte page past 1 GiB, which a test database never
/// reaches.</para>
/// <para>Linux and macOS: a descriptor from open(2). .NET emulates <see cref="FileShare"/> there with flock(2): opening
/// a <see cref="FileStream"/> with any share but <see cref="FileShare.None"/> takes <c>LOCK_SH | LOCK_NB</c> and throws
/// on <c>EWOULDBLOCK</c> (SafeFileHandle.Unix.cs, Init, .NET 10). On macOS flock and SQLite's fcntl byte-range locks
/// conflict. MEASURED (macOS 26, .NET 10): while a SQLite connection held a RESERVED or EXCLUSIVE lock, that open
/// failed with "The process cannot access the file ... because it is being used by another process", from this
/// process and from another; the same open of a descriptor from open(2) read every byte. On Linux the two kinds of
/// lock are independent, so the flock never conflicts, and the plain descriptor behaves the same.</para>
/// <para>The switch that turns the flock off, System.IO.DisableFileLocking, is read once per process, so it would change
/// every file the product opens in this test process, not only this copy.</para>
/// <para>Closing the descriptor releases every fcntl lock this process holds on the file, SQLite's included (POSIX;
/// ADR-0096). Closing a FileStream does the same, so this is no change from the FileStream it replaces; callers copy
/// a source that only the test itself uses.</para>
/// </summary>
internal static class LockFreeCopy
{
    // open(2) flag for reading only: 0 on Linux and on macOS.

    /// <summary>Copies every byte of <paramref name="from"/> to a new or truncated <paramref name="to"/>.</summary>
    public static void Copy(string from, string to)
    {
        using var input = OpenForReading(from);
        using var output = new FileStream(to, FileMode.Create, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }

    // The library's own lock-free open (LockFreeRead): on Linux and macOS a descriptor from open(2), which takes no flock,
    // so the copy never collides with SQLite's fcntl locks on macOS; on Windows the share-mode FileStream it has always
    // used. One implementation, covered by LockFreeReadTests on every system.
    private static FileStream OpenForReading(string path) =>
        Metatron.Sqlite.LockFreeRead.Open(path, bufferSize: 4096, FileOptions.None);
}
