using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;

namespace Metatron.Tests.Fakes;

/// <summary>
/// The file layers (VFSes) SQLite actually runs a connection's main database file on, asked of SQLite itself, not read
/// back from the connection string: a test that reads the <c>Vfs</c> keyword proves only what was requested.
/// </summary>
internal static partial class SqliteVfsName
{
    // SQLITE_FCNTL_VFSNAME (sqlite3.h, https://sqlite.org/c3ref/c_fcntl_begin_atomic_write.html): sqlite3_file_control
    // returns the names of every VFS shim over the file and of the VFS at the bottom, joined by "/", in memory the caller
    // frees with sqlite3_free.
    private const int FileControlVfsName = 12;

    /// <summary>
    /// The VFS names SQLite reports for <paramref name="connection"/>'s main database file, shims first
    /// ("multipleciphers-win32/win32" under SQLite3MultipleCiphers' layer, "win32" without it).
    /// </summary>
    internal static string Of(SqliteConnection connection)
    {
        var names = IntPtr.Zero;
        var result = FileControl(connection.Handle!.DangerousGetHandle(), "main", FileControlVfsName, ref names);
        result.Should().Be(0, "SQLITE_OK: every VFS answers SQLITE_FCNTL_VFSNAME");
        try
        {
            return Marshal.PtrToStringUTF8(names) ?? "";
        }
        finally
        {
            Free(names);
        }
    }

    // The same native SQLite library Microsoft.Data.Sqlite runs on (the SQLite3MC bundle's "sqlite3mc"), so the
    // connection handle is valid in it.
    [LibraryImport("sqlite3mc", EntryPoint = "sqlite3_file_control", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int FileControl(IntPtr db, string databaseName, int operation, ref IntPtr argument);

    [LibraryImport("sqlite3mc", EntryPoint = "sqlite3_free")]
    private static partial void Free(IntPtr memory);
}
