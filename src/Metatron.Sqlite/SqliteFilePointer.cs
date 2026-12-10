using System.Runtime.InteropServices;
using SQLitePCL;

namespace Metatron.Sqlite;

/// <summary>
/// Reaches the <c>sqlite3_file</c> object behind a connection's main database (SQLite's
/// <c>SQLITE_FCNTL_FILE_POINTER</c>), so the adapter can read the file through SQLite's own file layer instead of a
/// descriptor of its own (ADR-0097). SQLitePCLRaw 3.0.2 does not expose <c>sqlite3_file_control</c>, so this resolves
/// that one export from the native SQLite library the provider already loaded, and proves it is the same library
/// before it hands out any pointer.
/// </summary>
internal static unsafe class SqliteFilePointer
{
    // SQLITE_FCNTL_FILE_POINTER (sqlite.h: 7): sqlite3_file_control stores the connection's sqlite3_file* for the named
    // database into its fourth argument and returns SQLITE_OK (main.c, sqlite3_file_control, SQLite 3.53.0). It answers
    // this op itself, without calling the VFS, so it works on every VFS.
    private const int FileControlFilePointer = 7;

    private static readonly Lazy<NativeExports> Exports = new(ResolveExports);

    /// <summary>
    /// The <c>sqlite3_file*</c> of <paramref name="connection"/>'s main database. It stays valid until the connection
    /// closes; the caller holds a reference on <paramref name="connection"/> for as long as it uses the pointer.
    /// </summary>
    /// <exception cref="InvalidOperationException">The native library that runs the connection could not be reached,
    /// or SQLite reports no open file for the main database.</exception>
    internal static IntPtr MainDatabaseFile(sqlite3 connection)
    {
        var fileControl = Exports.Value.FileControl;
        IntPtr file = 0;
        var added = false;
        try
        {
            connection.DangerousAddRef(ref added);
            // The schema name is passed as a NUL-terminated UTF-8 string; the literal carries its own terminator.
            fixed (byte* main = "main\0"u8)
            {
                var rc = fileControl(connection.DangerousGetHandle(), main, FileControlFilePointer, &file);
                if (rc != raw.SQLITE_OK || file == 0)
                {
                    throw new InvalidOperationException(
                        $"SQLite did not return the file object of the main database (SQLITE_FCNTL_FILE_POINTER returned {rc}).");
                }
            }
        }
        finally
        {
            if (added)
                connection.DangerousRelease();
        }

        return file;
    }

    // Loads the provider's native library by the name the provider itself reports, and takes two exports from it:
    // sqlite3_file_control, and sqlite3_libversion to prove the module is the provider's. NativeLibrary.Load searches as
    // a DllImport of this assembly would, but it does not run a resolver registered with SetDllImportResolver (MS Learn,
    // NativeLibrary.Load(String, Assembly, Nullable<DllImportSearchPath>)), so it could in principle find another copy of
    // SQLite. Handing a connection pointer from one copy to another copy's function would corrupt memory, and a second
    // copy would also keep its own table of open files and locks, which is what ADR-0097 relies on. sqlite3_libversion
    // returns the address of the library's own sqlite3_version array (main.c), so the two copies agree on that address
    // only when they are one module. The handle is never freed: the provider keeps the library loaded for the process.
    private static NativeExports ResolveExports()
    {
        SqliteProvider.EnsureInitialized();
        var libraryName = raw.GetNativeLibraryName();
        if (!NativeLibrary.TryLoad(libraryName, typeof(SqliteFilePointer).Assembly, searchPath: null, out var module))
        {
            throw new InvalidOperationException(
                $"Could not load the native SQLite library '{libraryName}' that the SQLitePCLRaw provider uses.");
        }

        if (!NativeLibrary.TryGetExport(module, "sqlite3_file_control", out var fileControl)
            || !NativeLibrary.TryGetExport(module, "sqlite3_libversion", out var libVersion))
        {
            throw new InvalidOperationException(
                $"The native SQLite library '{libraryName}' does not export sqlite3_file_control and sqlite3_libversion.");
        }

        var ours = ((delegate* unmanaged[Cdecl]<byte*>)libVersion)();
        fixed (byte* providers = raw.sqlite3_libversion())
        {
            if (ours != providers)
            {
                throw new InvalidOperationException(
                    $"The native SQLite library '{libraryName}' found by name is not the one the SQLitePCLRaw provider "
                    + "loaded, so the replication base cannot be read through it. Check that exactly one SQLite native "
                    + "library ships with the application.");
            }
        }

        return new NativeExports((delegate* unmanaged[Cdecl]<IntPtr, byte*, int, IntPtr*, int>)fileControl);
    }

    // int sqlite3_file_control(sqlite3*, const char *zDbName, int op, void*) (sqlite.h). SQLite's API functions use the
    // C calling convention, as the provider's own DllImports declare (CallingConvention.Cdecl).
    private sealed class NativeExports(delegate* unmanaged[Cdecl]<IntPtr, byte*, int, IntPtr*, int> fileControl)
    {
        public delegate* unmanaged[Cdecl]<IntPtr, byte*, int, IntPtr*, int> FileControl { get; } = fileControl;
    }
}
