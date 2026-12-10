using Metatron.Sqlite;

namespace Metatron.Tool;

// Whether the operating system lets this process read the bytes of a database. Through SQLite3MultipleCiphers' file
// layer, which every keyed open uses, SQLite receives a read the operating system refused (a byte range another
// process has locked, which Windows enforces, or an I/O error) as the page buffer as it was: zeros, or bytes another
// page left in that memory. It then judges that page by its content: "file is not a database" for page 1, "database
// disk image is malformed" for any other, and a keyed page fails the cipher's authentication. Through SQLite's own
// layer (every keyless open, SqliteOsLayer) the same read is an I/O error. Before the inspector reports a database as
// corrupt, encrypted, or holding a damaged row, or reports an I/O error, it reads the bytes itself, and a refused read
// is the answer: the file is locked or cannot be read (exit 2).
//
// The bytes are read by the library's reader (FileReadCheck), which steps over SQLite's lock bytes. Every caller runs
// this after the inspector's own connection is closed, so on Linux and macOS, where closing the reader's descriptor
// releases this process's fcntl locks on the file, there is no lock of the inspector's left to release.
internal static class FileReadability
{
    /// <summary>Read every byte of the file.</summary>
    public const long WholeFile = FileReadCheck.WholeFile;

    /// <summary>
    /// Why the first <paramref name="databaseBytes"/> bytes of the database, or any byte of its write-ahead log when
    /// one is present, cannot be read; null when they all can.
    /// </summary>
    public static string? WhyDatabaseUnreadable(string dbPath, long databaseBytes = WholeFile)
    {
        if (FileReadCheck.ReadFailure(dbPath, databaseBytes, skipSqliteLockBytes: true) is { } failure
            && Describe(failure) is { } unreadable)
        {
            return unreadable;
        }

        // SQLite reads the newest version of a page from the write-ahead log, so a refused read there is judged the
        // same way as one in the database file. The log is optional, and a writer may delete it at any moment by
        // checkpointing; a log that is not there holds no byte SQLite could have been refused. SQLite takes no byte
        // lock on the log itself (its WAL locks live in the -shm file), so every byte of it is read.
        var wal = SqliteSidecar.WalPath(dbPath);
        return FileReadCheck.ReadFailure(wal, WholeFile, skipSqliteLockBytes: false) is { } walFailure
            && !FileReadCheck.IsMissing(walFailure)
            ? Describe(walFailure)
            : null;
    }

    /// <summary>
    /// The plain-language reason for a failed read of a file, with the move that helps; null when
    /// <paramref name="exception"/> is not a refused read.
    /// </summary>
    public static string? Describe(Exception exception) => exception switch
    {
        _ when FileReadCheck.IsLockViolation(exception) || FileReadCheck.IsSharingViolation(exception) =>
            "another process has locked the file. Close the program that holds it, or wait for it to finish, and run the inspector again.",
        UnauthorizedAccessException => "permission denied.",
        IOException io => io.Message,
        _ => null,
    };
}
