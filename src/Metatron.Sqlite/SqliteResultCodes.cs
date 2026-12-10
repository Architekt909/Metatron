namespace Metatron.Sqlite;

// The SQLite result codes Metatron reacts to, named once (sqlite.org/rescode.html). Primary codes are compared
// with SqliteException.SqliteErrorCode; an extended code, with SqliteException.SqliteExtendedErrorCode.
internal static class SqliteResultCodes
{
    // SQLITE_PERM (primary 3): a `file:` URI asked for an access mode the open flags do not allow (a read-only open, ADR-0101).
    internal const int Permission = 3;

    // SQLITE_BUSY (primary 5): a lock could not be acquired within the busy-timeout budget.
    internal const int Busy = 5;

    // SQLITE_LOCKED (primary 6): a table in the same database is locked by this or a shared-cache connection.
    internal const int Locked = 6;

    // SQLITE_READONLY (primary 8): a read-only connection would have to change a file, for example to finish crash
    // recovery (a hot rollback journal, or a write-ahead-log index it cannot rebuild).
    internal const int ReadOnly = 8;

    // SQLITE_READONLY_DIRECTORY (extended 1544): SQLite had to create a file beside the database and the directory refused.
    internal const int ReadOnlyDirectory = 1544;

    // SQLITE_IOERR (primary 10): the operating system reported an error on a read, write, sync or lock of a file.
    internal const int IoError = 10;

    // SQLITE_CORRUPT (primary 11): a page or b-tree is malformed. SQLite3MultipleCiphers also returns it for a page
    // other than the first whose authentication failed.
    internal const int Corrupt = 11;

    // SQLITE_CANTOPEN (primary 14): the database file or its directory could not be opened.
    internal const int CantOpen = 14;

    // SQLITE_NOTADB (primary 26): the file is not a database. SQLite3MultipleCiphers also returns it for an
    // encrypted file opened with the wrong key, or with none.
    internal const int NotADatabase = 26;

    // Extended codes of SQLITE_IOERR (sqlite3.h: SQLITE_IOERR | (n << 8)) that say which file operation failed.
    // SQLITE_IOERR_READ (266), SQLITE_IOERR_SHORT_READ (522) and SQLITE_IOERR_IN_PAGE (8714, a fault reading a
    // memory-mapped page): a read.
    internal const int IoErrorRead = 266;
    internal const int IoErrorShortRead = 522;
    internal const int IoErrorInPage = 8714;

    // SQLITE_IOERR_WRITE (778), SQLITE_IOERR_FSYNC (1034), SQLITE_IOERR_DIR_FSYNC (1290) and SQLITE_IOERR_TRUNCATE
    // (1546): a write, a flush to storage, or a change of the file's size.
    internal const int IoErrorWrite = 778;
    internal const int IoErrorFsync = 1034;
    internal const int IoErrorDirFsync = 1290;
    internal const int IoErrorTruncate = 1546;

    // SQLITE_IOERR_NOMEM (3082): an allocation failed during a file operation.
    internal const int IoErrorNoMemory = 3082;

    // SQLITE_CONSTRAINT_UNIQUE (extended 2067): an INSERT or UPDATE violated a UNIQUE constraint or index.
    internal const int ConstraintUnique = 2067;
}
