using System.Globalization;
using System.Runtime.InteropServices;
using SQLitePCL;

namespace Metatron.Sqlite;

/// <summary>
/// A read-only, seekable stream over the raw bytes of a database file, read through SQLite's own operating-system file
/// layer (ADR-0097). It opens a connection that never runs a statement, takes the connection's file object and reads
/// it with the file's own <c>xRead</c>. Two properties follow, and the replication base needs both:
/// <list type="bullet">
/// <item><description>The bytes are the file as it lies on disk. The OS layer (<c>unix</c> or <c>win32</c>) has no
/// codec, so an encrypted store's pages come back as ciphertext, with the ChaCha20 salt in the first 16 bytes
/// (ADR-0072).</description></item>
/// <item><description>SQLite owns the descriptor. On Linux and macOS, closing a descriptor releases every lock the
/// process holds on the file; SQLite's unix layer knows every descriptor its connections have on one file
/// (<c>unixInodeInfo</c>) and, while any of them holds a lock, keeps the descriptor open until the last lock clears
/// (os_unix.c, <c>unixClose</c> and <c>setPendingFd</c>). A <see cref="FileStream"/> gets no such care.</description></item>
/// </list>
/// </summary>
/// <remarks>
/// The length is fixed when the stream opens. A read that finds the file shorter than that fails, so a file that
/// changed under the copy is an error, never a torn base. Reads are synchronous: each is one positioned read of the
/// caller's buffer from a local file, and the stream never allocates a buffer of its own.
/// </remarks>
internal sealed unsafe class DatabaseFileStream : Stream
{
    private readonly sqlite3 _connection;
    private readonly IntPtr _file;
    private readonly delegate* unmanaged[Cdecl]<IntPtr, byte*, int, long, int> _read;
    private readonly string _path;
    private readonly long _length;
    private long _position;
    private bool _disposed;

    private DatabaseFileStream(sqlite3 connection, IntPtr file, IoMethods* methods, string path)
    {
        _connection = connection;
        _file = file;
        _read = methods->Read;
        _path = path;
        _length = FileSize(file, methods, path);
    }

    /// <summary>
    /// Opens the database file at <paramref name="databasePath"/> read-only through <see cref="SqliteOsVfs.Name"/>.
    /// <paramref name="databasePath"/> must be a file name, not a <c>file:</c> URI: the open flags do not keep a URI out,
    /// because the bundled SQLite is built with <c>SQLITE_USE_URI</c> and reads a <c>file:</c> name as a URI even without
    /// <c>SQLITE_OPEN_URI</c> (MEASURED on 3.53.0: <c>sqlite3_compileoption_used</c>, and an open without the flag that
    /// reached the decoded path). The connection is never keyed and never
    /// runs a statement, so it takes no lock and never opens the write-ahead log: opening a database file reads only its
    /// 100-byte header, and without a lock (btree.c, <c>sqlite3BtreeOpen</c>; pager.c, <c>sqlite3PagerReadFileheader</c>).
    /// </summary>
    /// <exception cref="IOException">SQLite could not open the file, or could not report its size.</exception>
    /// <exception cref="InvalidOperationException">SQLite reported no file object for the database.</exception>
    internal static DatabaseFileStream Open(string databasePath)
    {
        SqliteProvider.EnsureInitialized();

        // SQLITE_OPEN_READONLY: never write. No SQLITE_OPEN_URI: the argument is a path, never a URI (see above).
        var rc = raw.sqlite3_open_v2(databasePath, out var connection, raw.SQLITE_OPEN_READONLY, SqliteOsVfs.Name);
        if (rc != raw.SQLITE_OK)
        {
            var reason = connection is null ? raw.sqlite3_errstr(rc).utf8_to_string() : raw.sqlite3_errmsg(connection).utf8_to_string();
            connection?.Dispose();
            throw new IOException(
                $"Could not open the database file '{databasePath}' to read the replication base: {reason} (SQLite code {rc}).");
        }

        try
        {
            var file = SqliteFilePointer.MainDatabaseFile(connection);

            // A sqlite3_file starts with its method table (sqlite.h, struct sqlite3_file). SQLite leaves it null for a
            // file it did not open, which an in-memory database would be.
            var methods = *(IoMethods**)file;
            if (methods is null || methods->Version < 1)
                throw new InvalidOperationException($"SQLite reports no open file for '{databasePath}', so it has no raw bytes to read.");

            return new DatabaseFileStream(connection, file, methods, databasePath);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <inheritdoc/>
    public override bool CanRead => !_disposed;

    /// <inheritdoc/>
    public override bool CanSeek => !_disposed;

    /// <inheritdoc/>
    public override bool CanWrite => false;

    /// <summary>The file's length when the stream opened.</summary>
    public override long Length
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _length;
        }
    }

    /// <inheritdoc/>
    public override long Position
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _position;
        }
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ObjectDisposedException.ThrowIf(_disposed, this);
            _position = value;
        }
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    /// <inheritdoc/>
    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var count = (int)Math.Min(buffer.Length, Math.Max(0, _length - _position));
        if (count == 0)
            return 0;

        ReadAt(_position, buffer[..count]);
        _position += count;
        return count;
    }

    /// <inheritdoc/>
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<int>(cancellationToken);

        // The read is one positioned read of a local file (see remarks), so it runs on the caller's thread; a failure is
        // returned in the task, as an asynchronous read reports it.
        try
        {
            return ValueTask.FromResult(Read(buffer.Span));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return ValueTask.FromException<int>(ex);
        }
    }

    /// <inheritdoc/>
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, "Not a SeekOrigin value."),
        };
        if (target < 0)
            throw new IOException("Cannot seek before the start of the database file.");

        _position = target;
        return target;
    }

    /// <inheritdoc/>
    public override void Flush()
    {
        // Nothing is ever written, so there is nothing to flush.
    }

    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException("The database file stream is read-only.");

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("The database file stream is read-only.");

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            // sqlite3_close_v2 through the SafeHandle. The unix layer's close keeps the descriptor open while any
            // connection in the process holds a lock on the file (unixClose), so no lock is lost here. A read still in
            // flight holds a reference on the handle, which delays the close until that read returns.
            _connection.Dispose();
        }

        base.Dispose(disposing);
    }

    // Reads exactly destination.Length bytes at offset through the file's xRead. xRead returns SQLITE_OK when it filled
    // the buffer, SQLITE_IOERR_SHORT_READ when the file ended first (it zero-fills the rest; os_unix.c unixRead, os_win.c
    // winRead), and another SQLITE_IOERR code when the system refused the read.
    private void ReadAt(long offset, Span<byte> destination)
    {
        var added = false;
        try
        {
            _connection.DangerousAddRef(ref added);
            int rc;
            fixed (byte* target = destination)
                rc = _read(_file, target, destination.Length, offset);

            if (rc == raw.SQLITE_IOERR_SHORT_READ)
            {
                throw new IOException(
                    $"The database file '{_path}' became shorter than the {_length.ToString(CultureInfo.InvariantCulture)} bytes "
                    + "it held when the replication base began; the base was not shipped. Only the replication pump may "
                    + "checkpoint a replicating store.");
            }

            if (rc != raw.SQLITE_OK)
                throw new IOException($"Could not read the database file '{_path}' for the replication base: {Describe(rc)}.");
        }
        finally
        {
            if (added)
                _connection.DangerousRelease();
        }
    }

    // The file's size through its xFileSize, which fstat()s the descriptor on Unix (unixFileSize) and calls
    // GetFileSizeEx on Windows (winFileSize).
    private static long FileSize(IntPtr file, IoMethods* methods, string path)
    {
        long size;
        var rc = methods->FileSize(file, &size);
        if (rc != raw.SQLITE_OK)
            throw new IOException($"Could not read the size of the database file '{path}' for the replication base: {Describe(rc)}.");

        return size;
    }

    private static string Describe(int rc) =>
        $"{raw.sqlite3_errstr(rc).utf8_to_string()} (SQLite code {rc.ToString(CultureInfo.InvariantCulture)})";

    // The head of struct sqlite3_io_methods (sqlite.h), the public VFS interface every file object carries: iVersion,
    // then one function pointer per method in this order. Sequential layout pads iVersion to the pointer alignment, as a
    // C compiler does. Only the members up to xFileSize are declared; the rest are never touched through this type.
    [StructLayout(LayoutKind.Sequential)]
    private struct IoMethods
    {
        public int Version;
        public delegate* unmanaged[Cdecl]<IntPtr, int> Close;
        public delegate* unmanaged[Cdecl]<IntPtr, byte*, int, long, int> Read;
        public delegate* unmanaged[Cdecl]<IntPtr, byte*, int, long, int> Write;
        public delegate* unmanaged[Cdecl]<IntPtr, long, int> Truncate;
        public delegate* unmanaged[Cdecl]<IntPtr, int, int> Sync;
        public delegate* unmanaged[Cdecl]<IntPtr, long*, int> FileSize;
    }
}
