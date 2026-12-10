using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Metatron.Tool;

// Plain-language descriptions of the SQLite failures the inspector can meet while opening or reading a database,
// each with the move that helps. Used both at open and for a failure that surfaces mid-read, so the same condition
// reads the same way wherever it happens.
internal static class SqliteFailure
{
    public static string Describe(SqliteException ex) => ex.SqliteErrorCode switch
    {
        SqliteResultCode.Busy or SqliteResultCode.Locked =>
            "another connection holds a lock on the database (a writer in the middle of a transaction). Run the inspector again when it has finished.",
        SqliteResultCode.ReadOnly => ex.SqliteExtendedErrorCode switch
        {
            SqliteResultCode.ReadOnlyRollback =>
                "an interrupted write left a hot journal beside it, and reading the database means rolling that journal back, which writes to it. "
                + "The inspector opens read-only and never writes. Recover a copy instead: copy the database together with its '-journal' file, "
                + "open the copy once with its application or the sqlite3 shell, and inspect the copy. Opening the original with a writer changes it.",
            SqliteResultCode.ReadOnlyRecovery or SqliteResultCode.ReadOnlyCantInit =>
                "its write-ahead log must be recovered before it can be read, which writes to the database, and the inspector opens read-only and never writes. "
                + "Recover a copy instead: copy the database together with its '-wal' and '-shm' files, open the copy once with its application or "
                + "the sqlite3 shell, and inspect the copy. Opening the original with a writer changes it.",
            _ => "SQLite needs to write in order to read it, and the inspector opens read-only and never writes.",
        },
        SqliteResultCode.CantOpen =>
            "SQLite could not open the file. Check that it is readable. A database in WAL mode also needs its '-wal' and '-shm' files beside it, "
            + "or a folder SQLite can create them in.",
        SqliteResultCode.IoError =>
            "the operating system reported an I/O error while reading it. The disk may be failing, or another program may hold the file.",
        _ => string.Create(CultureInfo.InvariantCulture,
            $"SQLite reported \"{SQLitePCL.raw.sqlite3_errstr(ex.SqliteErrorCode).utf8_to_string()}\" (result code {ex.SqliteErrorCode})."),
    };
}
