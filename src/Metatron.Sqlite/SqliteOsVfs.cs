namespace Metatron.Sqlite;

// The file layer (SQLite's "VFS", its operating-system interface) an unencrypted file-backed store opens through
// (ADR-0096). SQLite3MultipleCiphers registers its own VFS as the default, wrapping SQLite's default one. In the pinned
// bundle (2.3.3) that wrapper's read method returns every error of the wrapped file except a short read as success
// (mcIoRead in sqlite3mc_vfs.c), so SQLite takes the page buffer the read never filled (zeros, or bytes a recycled page
// left there) as a page of the database, of its write-ahead log or of a journal: it reports the database as corrupt, or
// returns rows the file does not hold. A database opened without a key needs nothing from the wrapper: without a key it
// passes every byte through unchanged and hands every lock and shared-memory call straight to the wrapped file. So an
// unkeyed connection opens through the wrapped VFS itself, which reports a refused read as the I/O error it is, and
// shares the same locks, the same WAL index and the same bytes with any connection that goes through the wrapper.
// The inspector (Metatron.Tool) opens its keyless connections through the same name, so the two never disagree.
internal static class SqliteOsVfs
{
    /// <summary>
    /// The name of SQLite's default VFS on this operating system, the one SQLite3MultipleCiphers wraps: <c>win32</c>
    /// on Windows (os_win.c registers it as the default), <c>unix</c> everywhere else. Every build of os_unix.c, the
    /// file layer of every system that is not Windows, registers a VFS named <c>unix</c> first in its table and makes
    /// it the default unless the build names another with <c>SQLITE_DEFAULT_UNIX_VFS</c> (os_unix.c,
    /// <c>sqlite3_os_init</c>, SQLite 3.53.0); on macOS it is the auto-selecting variant, which uses the same POSIX
    /// locks on a local disk. The keyed-open probe in the tests reads the name of the VFS the wrapper wraps and checks
    /// it against this one on every operating system the suite runs on.
    /// </summary>
    internal static string Name { get; } = OperatingSystem.IsWindows() ? "win32" : "unix";
}
