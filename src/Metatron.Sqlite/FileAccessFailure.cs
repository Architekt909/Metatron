using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

// Turns a SQLite failure that is really a refused file access into an error that says so (ADR-0096). A read the
// operating system refuses (on Windows, a byte range another process has locked) reaches the caller in one of three
// shapes: SQLITE_IOERR when the connection's file layer reports it; SQLITE_CORRUPT or SQLITE_NOTADB when the page
// buffer the read never filled was judged as a page instead (a keyed store: SQLite3MultipleCiphers drops the error and
// the cipher's page authentication then rejects the buffer). "Corrupt" and "not a database / wrong key" are the wrong
// verdicts for a file another program holds, so on Windows, before either stands, the adapter reads the file itself:
// a read the operating system refuses is the answer. Every member runs only on a failure path, never on a successful
// operation.
//
// Only on Windows. There a byte-range lock refuses a read, which is the case the check exists for, and closing the
// check's own handle releases only that handle's locks (MEASURED: a second handle opened and closed in the same process
// leaves the first handle's lock in force). On Linux and macOS a lock never refuses a read (POSIX record locks are
// advisory), so the check could find only a disk error or a missing permission, and it would cost the store its locks:
// closing any descriptor on the database releases every fcntl lock this process holds on it, SQLite's included
// (FileReadCheck). A store whose SHARED lock is gone can have its write-ahead log checkpointed and deleted by another
// process while it is still writing to it. So there the store never opens the file itself; an unencrypted store still
// reports a disk error as SQLITE_IOERR, because it reads through SQLite's own layer (ADR-0096), and an encrypted store
// reports it as SQLite does until the bundle carries the upstream SQLite3MultipleCiphers fix.
//
// The cause the check finds is also a value, not only words (ADR-0098): a StoreFileAccessCause on the
// StoreFileAccessException an operation throws and on the StoreOpenException an open throws. A cause is named only from
// the error the operating system gave the check's own open or read, so it exists on Windows alone; everywhere else, and
// whenever that read succeeds, the cause is NotDetermined.
internal static class FileAccessFailure
{
    // SQLITE_MAX_PAGE_SIZE (sqlite.org/limits.html): SQLITE_NOTADB is decided on page 1 alone, which lies within this
    // many bytes of the start of the file.
    private const long LargestPageBytes = 65536;

    // The key under which an exception records that its file was read and read cleanly, so a failure that passes two
    // translation points (a read's own connection failing at open, then the read that opened it) reads the file once.
    private const string FileReadCleanlyKey = "Metatron.Sqlite.FileAccessFailure.FileReadCleanly";

    /// <summary>
    /// True when <paramref name="exception"/> has a result code a refused file access can produce, so the file is worth
    /// reading before the error stands. A cheap code test, safe for an exception filter; the read itself happens in
    /// <see cref="ForOperation"/> or <see cref="ForOpen"/>, after the connection and any gate have been released.
    /// </summary>
    internal static bool MayBeRefusedAccess(SqliteException exception) =>
        exception.SqliteErrorCode is SqliteResultCodes.IoError or SqliteResultCodes.Corrupt or SqliteResultCodes.NotADatabase;

    /// <summary>
    /// The error for a store operation (a read or a write after the store opened) that failed because the file could
    /// not be accessed, wrapping the SQLite error; null when nothing shows a refused access and the SQLite error stands.
    /// </summary>
    internal static StoreFileAccessException? ForOperation(SqliteException exception, string dataSource) =>
        Classify(exception, dataSource) is { } refusal
            ? new StoreFileAccessException(refusal.Cause, $"Could not access the Metatron database at '{FileNamedDataSource.ForMessage(dataSource)}': {refusal.Reason}", exception)
            : null;

    /// <summary>
    /// The error for an open of the store that failed because the file could not be accessed, wrapping the SQLite
    /// error; null when nothing shows a refused access and the SQLite error stands.
    /// </summary>
    internal static StoreOpenException? ForOpen(SqliteException exception, string dataSource) =>
        Classify(exception, dataSource) is { } refusal
            ? OpenFailure(refusal, exception, dataSource)
            : null;

    /// <summary>
    /// The error for an open that failed with <c>SQLITE_CANTOPEN</c> when, on Windows, the operating system refuses this
    /// process's own open of the database, its write-ahead log or its rollback journal because another program holds
    /// the file or because access is denied (ADR-0098); null when the check finds neither, and the caller's general
    /// "could not be opened" error stands. Only a lock and a denied access are named: any other error from the check's
    /// open (a path Windows rejects, too many open files) says nothing more than SQLite's own.
    /// </summary>
    internal static StoreOpenException? ForCantOpen(SqliteException exception, string dataSource)
    {
        if (exception.SqliteErrorCode != SqliteResultCodes.CantOpen || CheckablePath(dataSource) is not { } checkedPath)
            return null;

        // Zero bytes: each file is opened with SQLite's sharing and closed, never read. SQLite's own open failed, so only
        // an open can show why; a byte-range lock never refuses one.
        return WhyUnreadable(checkedPath, databaseBytes: 0, sidecarBytes: 0) is { Cause: not StoreFileAccessCause.NotDetermined } refusal
            ? OpenFailure(refusal, exception, dataSource)
            : null;
    }

    private static StoreOpenException OpenFailure(Refusal refusal, SqliteException exception, string dataSource) =>
        new(StoreOpenFailure.CannotOpen, refusal.Cause, $"Could not open the Metatron database at '{FileNamedDataSource.ForMessage(dataSource)}': {refusal.Reason}", exception);

    // Why the failure was a refused access, with the move that helps and the cause it shows; null when it was not.
    // SQLITE_IOERR is always a failed access, so it always gets a reason: the named one when the file still refuses a
    // read, otherwise one worded by what failed, with no cause. SQLITE_CORRUPT and SQLITE_NOTADB are a failed access only
    // when the file refuses a read now; a file that reads cleanly, or one that was not read, keeps SQLite's verdict. The
    // bytes read are those the verdict rests on: page 1 for SQLITE_NOTADB, the whole file for the others, and in either
    // case the write-ahead log and rollback journal, from which SQLite also reads pages.
    private static Refusal? Classify(SqliteException exception, string dataSource)
    {
        if (!MayBeRefusedAccess(exception))
            return null;

        var checkedPath = CheckablePath(dataSource);
        if (checkedPath is not null && !exception.Data.Contains(FileReadCleanlyKey))
        {
            var databaseBytes = exception.SqliteErrorCode == SqliteResultCodes.NotADatabase ? LargestPageBytes : FileReadCheck.WholeFile;
            if (WhyUnreadable(checkedPath, databaseBytes, FileReadCheck.WholeFile) is { } unreadable)
                return unreadable;
            exception.Data[FileReadCleanlyKey] = true;
        }

        return exception.SqliteErrorCode == SqliteResultCodes.IoError
            ? new Refusal(StoreFileAccessCause.NotDetermined, IoErrorReason(exception.SqliteExtendedErrorCode, fileWasRead: checkedPath is not null))
            : null;
    }

    // The file the check reads, or null when it reads none: on any system but Windows (see the type's comment), for an
    // in-memory database, and for a SQLite filename URI (its path would have to be decoded exactly as SQLite decodes it,
    // and a wrong decoding would read a different file).
    private static string? CheckablePath(string dataSource) =>
        !OperatingSystem.IsWindows()
        || SqliteConnectionFactory.IsInMemory(dataSource)
        || FileNamedDataSource.IsSqliteUri(dataSource)
            ? null
            : dataSource;

    // The reason for a SQLITE_IOERR whose file reads cleanly now, or was not read. Worded by the operation SQLite reports
    // (its extended result code, sqlite.org/rescode.html): only a read can have been refused by a lock, and a failed
    // write or flush may have left the operation undone, so the storage is checked before anything is retried.
    private static string IoErrorReason(int extendedCode, bool fileWasRead)
    {
        var code = extendedCode.ToString(CultureInfo.InvariantCulture);
        return extendedCode switch
        {
            SqliteResultCodes.IoErrorRead or SqliteResultCodes.IoErrorShortRead or SqliteResultCodes.IoErrorInPage when fileWasRead =>
                $"the operating system refused a read of the file (SQLite extended result code {code}), and every byte of "
                + "it reads now. The likely cause is a lock another program held on part of the file and has released (a "
                + "backup, sync or antivirus tool), or a transient error of the disk or network share it is on. Retry; if it "
                + "happens again, check that storage and the programs that open the file.",
            // Not read: a data source this check does not read, or any system but Windows, where no lock refuses a read.
            SqliteResultCodes.IoErrorRead or SqliteResultCodes.IoErrorShortRead or SqliteResultCodes.IoErrorInPage =>
                $"the operating system reported an error reading the file (SQLite extended result code {code}). The disk "
                + "or network share it is on may be failing"
                + (OperatingSystem.IsWindows() ? ", or another program may hold a lock on part of the file" : "")
                + ". Check that storage" + (OperatingSystem.IsWindows() ? " and the programs that open the file" : "")
                + ", then retry.",
            SqliteResultCodes.IoErrorWrite or SqliteResultCodes.IoErrorFsync or SqliteResultCodes.IoErrorDirFsync
                or SqliteResultCodes.IoErrorTruncate =>
                $"the operating system could not write the file or flush it to storage (SQLite extended result code "
                + $"{code}), so the operation did not complete. Check the disk or network share it is on (free space, "
                + "health, permissions) before you retry.",
            SqliteResultCodes.IoErrorNoMemory =>
                $"SQLite could not allocate memory for a file operation (SQLite extended result code {code}). Free memory "
                + "in this process or on the machine, then retry.",
            _ =>
                $"the operating system reported an I/O error on the file or a file beside it (SQLite extended result code "
                + $"{code}). Check the disk or network share it is on and the programs that open the file, then retry.",
        };
    }

    // Why the first `databaseBytes` bytes of the database, or the first `sidecarBytes` of its write-ahead log or
    // rollback journal, cannot be read; null when they all can (with zero bytes: when each one opens). Either sidecar may
    // be absent, and a writer may delete it at any moment; a file that is not there refuses nothing.
    private static Refusal? WhyUnreadable(string databasePath, long databaseBytes, long sidecarBytes)
    {
        var wal = SqliteSidecar.WalPath(databasePath);
        var journal = SqliteSidecar.RollbackJournalPath(databasePath);
        return WhyUnreadable(databasePath, "the file", databaseBytes, skipSqliteLockBytes: true)
            ?? WhyUnreadable(wal, $"its write-ahead log '{wal}'", sidecarBytes, skipSqliteLockBytes: false)
            ?? WhyUnreadable(journal, $"its rollback journal '{journal}'", sidecarBytes, skipSqliteLockBytes: false);
    }

    // A directory is skipped: Windows refuses to open one as a file with ERROR_ACCESS_DENIED, which would read as a
    // missing permission. SQLite fails on it for the same reason, and the caller's own message names that case.
    private static Refusal? WhyUnreadable(string path, string what, long byteCount, bool skipSqliteLockBytes) =>
        !Directory.Exists(path)
        && FileReadCheck.ReadFailure(path, byteCount, skipSqliteLockBytes) is { } failure
        && !FileReadCheck.IsMissing(failure)
            ? Describe(failure, what)
            : null;

    // The plain-language reason for a failed read of `what` (the database file, or one of its sidecars by name), with the
    // move that helps, and the cause the operating system's error shows. FileStream reports ERROR_ACCESS_DENIED as an
    // UnauthorizedAccessException, and a lock or sharing violation as an IOException that carries the Windows error in
    // its HResult (FileReadCheck). Any other error names no cause: it is not evidence of a lock or a permission.
    private static Refusal Describe(Exception failure, string what) => failure switch
    {
        _ when FileReadCheck.IsLockViolation(failure) => new(
            StoreFileAccessCause.Locked,
            $"another process has locked part of {what}, so the operating system refused to read it. Close the program "
            + "that holds the file (a backup, sync or antivirus tool, or another program that has it open), or wait for it "
            + "to finish, then retry."),
        _ when FileReadCheck.IsSharingViolation(failure) => new(
            StoreFileAccessCause.Locked,
            $"another process has {what} open and does not let others read it (it is locked), so the operating system "
            + "refused to read it. Close the program that holds the file, or wait for it to finish, then retry."),
        UnauthorizedAccessException => new(
            StoreFileAccessCause.PermissionDenied,
            $"this process is not allowed to read {what}. Check its permissions and the account the process runs as."),
        _ => new(
            StoreFileAccessCause.NotDetermined,
            $"the operating system could not read {what}: {failure.Message} Check the disk or network share it is on."),
    };

    // A refused access: its cause as far as the evidence shows, and the sentence that explains it with the move that helps.
    private readonly record struct Refusal(StoreFileAccessCause Cause, string Reason);
}
