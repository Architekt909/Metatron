using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Metatron.Sqlite;
using Microsoft.Win32.SafeHandles;

namespace Metatron.Tests;

/// <summary>
/// The one reader behind the store's refused-access check and the inspector's (<see cref="FileReadCheck"/>, ADR-0096).
/// Both callers go through it, so its lock-byte rule is tested once, here.
/// </summary>
[Trait("Platform", "Windows")] // Windows byte-range locks refuse reads; the test skips elsewhere
public sealed partial class FileReadCheckTests
{
    // SQLite's lock bytes start at PENDING_BYTE, the first byte past 1 GiB (os.h), and run for 512 bytes.
    private const long LockBytes = 0x40000000;

    [SkippableFact]
    [SupportedOSPlatform("windows")] // Tells the platform analyzer the lock calls below are reached only on Windows (it skips elsewhere).
    public void The_reader_steps_over_the_bytes_sqlite_locks_and_reads_the_rest()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows byte-range locks are mandatory; POSIX record locks are advisory and do not block a read.");

        // A database past 1 GiB holds SQLite's lock bytes: 512 bytes that another SQLite connection locks, some of them
        // exclusively, and that no page ever stores. A lock there says nothing about the data, so the reader must not
        // report it; a lock one byte later covers a page that holds data, and must be reported.
        var root = Directory.CreateTempSubdirectory("metatron-lockbytes-");
        try
        {
            var dbFile = Path.Combine(root.FullName, "large.db");
            using var holder = new FileStream(dbFile, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
            Skip.IfNot(MarkSparse(holder.SafeFileHandle), "the temp folder's file system has no sparse files, and the test would write 1 GiB.");
            holder.SetLength(LockBytes + 65536);

            holder.Lock(LockBytes, 512);
            FileReadCheck.ReadFailure(dbFile, FileReadCheck.WholeFile, skipSqliteLockBytes: true)
                .Should().BeNull("SQLite never stores data in the bytes it locks");
            holder.Unlock(LockBytes, 512);

            holder.Lock(LockBytes + 512, 1);
            var refused = FileReadCheck.ReadFailure(dbFile, FileReadCheck.WholeFile, skipSqliteLockBytes: true);
            refused.Should().NotBeNull("the byte after SQLite's lock bytes can hold data");
            FileReadCheck.IsLockViolation(refused!).Should().BeTrue("another handle's byte-range lock refused the read");
            holder.Unlock(LockBytes + 512, 1);

            // A write-ahead log or journal holds no lock bytes, so without the skip the same lock is reported.
            holder.Lock(LockBytes, 512);
            FileReadCheck.ReadFailure(dbFile, FileReadCheck.WholeFile, skipSqliteLockBytes: false)
                .Should().NotBeNull("only a database file's lock bytes are stepped over");
            holder.Unlock(LockBytes, 512);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    // FSCTL_SET_SPARSE: CTL_CODE(FILE_DEVICE_FILE_SYSTEM, 49, METHOD_BUFFERED, FILE_SPECIAL_ACCESS), winioctl.h. With no
    // input buffer it marks the file sparse, so a gigabyte of length costs no disk.
    private const uint SetSparse = 0x000900C4;

    [SupportedOSPlatform("windows")]
    private static bool MarkSparse(SafeFileHandle file) =>
        DeviceIoControl(file, SetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle device, uint ioControlCode, IntPtr inBuffer, uint inBufferSize,
        IntPtr outBuffer, uint outBufferSize, out uint bytesReturned, IntPtr overlapped);
}
