using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Metatron.Sqlite;

/// <summary>
/// Serializes the first mint of a named key across processes with <c>flock(2)</c> advisory locks (Metatron ADR-0079,
/// ADR-0118). <see cref="Acquire"/> takes an exclusive lock on the key's stripe file in
/// the location's primary directory, then, when the location names a legacy directory, tries the same on the key's lock
/// file there. It throws when the primary directory cannot be created or the stripe file cannot be opened, and holds no
/// primary lock only when <c>flock</c> itself is refused. A lock is held on an open descriptor, so it is released on
/// <see cref="Dispose"/>, on close and on process death, and a crashed holder never leaves a stale lock.
/// </summary>
/// <remarks>
/// A lock file is opened with a raw <c>open(2)</c> rather than a managed <see cref="FileStream"/> on purpose:
/// on Unix .NET's FileStream takes its own <c>flock</c> to emulate Windows share modes, which would collide with
/// the explicit <c>flock(LOCK_EX)</c> here on the same descriptor and defeat the mutual exclusion. A raw
/// descriptor carries no implicit lock, so the explicit one is the only lock on the file.
/// </remarks>
internal sealed partial class CrossProcessMintLock : IDisposable
{
    /// <summary>How many leading digest bytes pick a key's stripe file.</summary>
    internal const int StripeIndexBytes = 1;

    /// <summary>How many stripe files a primary directory can hold: one per value of the leading
    /// <see cref="StripeIndexBytes"/> digest bytes.</summary>
    internal const int StripeCount = 1 << (8 * StripeIndexBytes);

    /// <summary>The mode a created primary directory gets: read, write and search for the owner only.</summary>
    internal const UnixFileMode OwnerOnlyDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const string StripeFilePrefix = "metatron-mintlock-";
    private const string LegacyFilePrefix = "metatron-keymint-";
    private const string LockFileExtension = ".lock";

    // Each descriptor is >= 0 while its exclusive flock is held, and -1 when there is no lock: for the primary, a refused
    // flock (ADR-0079's accepted degradation, a filesystem that cannot advisory-lock); for the legacy, any failure.
    private int _primaryFd;
    private int _legacyFd;

    private CrossProcessMintLock(int primaryFd, int legacyFd)
    {
        _primaryFd = primaryFd;
        _legacyFd = legacyFd;
    }

    /// <summary>
    /// Acquires the cross-process first-mint lock of <paramref name="schemaName"/> + <paramref name="keyName"/> in
    /// <paramref name="location"/>, blocking until it is granted: the primary lock first, then the legacy one.
    /// </summary>
    /// <exception cref="CryptographicException">The primary directory cannot be created, or the stripe file in it cannot
    /// be opened.</exception>
    /// <exception cref="PlatformNotSupportedException">Not running on Linux, where <see cref="Posix.OpenCreate"/> passes
    /// open(2)'s mode correctly.</exception>
    internal static CrossProcessMintLock Acquire(MintLockLocation location, string schemaName, string keyName)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("CrossProcessMintLock opens its lock files through Posix.OpenCreate, which is correct only on Linux.");

        var digest = KeyDigest(schemaName, keyName);
        var primaryFd = LockPrimary(location.PrimaryDirectory, StripeFileName(digest));
        var legacyFd = location.LegacyDirectory is null
            ? -1
            : TryLockLegacy(location.LegacyDirectory, LegacyLockFileName(digest));
        return new CrossProcessMintLock(primaryFd, legacyFd);
    }

    /// <summary>The SHA-256 of the UTF-8 bytes of <paramref name="schemaName"/>, a NUL, and <paramref name="keyName"/>.</summary>
    internal static byte[] KeyDigest(string schemaName, string keyName) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(schemaName + "\0" + keyName));

    /// <summary>The stripe file name of a key digest: its first <see cref="StripeIndexBytes"/> bytes in lowercase hex.</summary>
    internal static string StripeFileName(ReadOnlySpan<byte> digest) =>
        StripeFilePrefix + Convert.ToHexStringLower(digest[..StripeIndexBytes]) + LockFileExtension;

    /// <summary>The per-key lock file name of the rule before ADR-0118: the whole digest in lowercase hex.</summary>
    internal static string LegacyLockFileName(ReadOnlySpan<byte> digest) =>
        LegacyFilePrefix + Convert.ToHexStringLower(digest) + LockFileExtension;

    /// <summary>Releases the locks, the legacy one first. Closing a descriptor drops its flock.</summary>
    public void Dispose()
    {
        Release(ref _legacyFd);
        Release(ref _primaryFd);
    }

    // Creates the primary directory (owner-only when it is new), opens the stripe file and locks it. A stripe file is
    // shared by every key whose digest starts with the same bytes and is never deleted: deleting a lock file another
    // process holds or waits on would let a third process lock a new file of the same name, and the lock would exclude
    // nothing. Striping bounds how many files that leaves.
    [SupportedOSPlatform("linux")]
    private static int LockPrimary(string directory, string fileName)
    {
        try
        {
            Directory.CreateDirectory(directory, OwnerOnlyDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CryptographicException(
                $"Could not create the key-mint lock directory '{directory}': {ex.Message} Failing closed: without the "
                + "lock two processes could create different keys under one name."
                + (ex is UnauthorizedAccessException ? " Fix the directory's owner or permissions and retry." : ""), ex);
        }

        var path = Path.Combine(directory, fileName);
        var fd = OpenLockFile(path);
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            throw new CryptographicException(
                $"Could not open the key-mint lock file '{path}': {Posix.DescribeErrno(errno)}. Failing closed: without the "
                + "lock two processes could create different keys under one name."
                + (Posix.IsPermissionDenied(errno) ? " Fix the file's owner or permissions and retry." : ""));
        }

        return LockOrClose(fd);
    }

    // The lock the rule before ADR-0118 takes. Best-effort: any failure leaves no legacy lock and the mint proceeds under
    // the primary lock.
    private static int TryLockLegacy(string directory, string fileName)
    {
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return -1;
        }

        var fd = OpenLockFile(Path.Combine(directory, fileName));
        return fd < 0 ? -1 : LockOrClose(fd);
    }

    // open(2) with O_CREAT, owner read and write, and close-on-exec so a child process never inherits the lock.
    private static int OpenLockFile(string path) =>
        Posix.RetryOnEintr(() => Posix.OpenCreate(path, Posix.ORdwr | Posix.OCreat | Posix.OCloexec, OwnerReadWrite));

    // Blocks in flock(LOCK_EX) until the lock is granted; on a refusal (ENOLCK and the like) closes the descriptor and
    // returns -1.
    private static int LockOrClose(int fd)
    {
        if (Posix.RetryOnEintr(() => Flock(fd, LockEx)) >= 0)
            return fd;

        _ = Posix.Close(fd);
        return -1;
    }

    private static void Release(ref int fd)
    {
        if (fd < 0)
            return;

        _ = Posix.Close(fd);
        fd = -1;
    }

    private const int LockEx = 2;  // LOCK_EX: 2 on Linux and Darwin alike.

    // 0600: owner read/write only. The mode is applied only via Posix.OpenCreate, which reads it solely because O_CREAT is
    // set (open(2) is variadic in C).
    private const uint OwnerReadWrite = 0x180;

    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static partial int Flock(int fd, int operation);
}
