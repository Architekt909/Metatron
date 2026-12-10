using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Metatron.Sqlite;

// Linux and macOS. .NET 10 reports no inode and no file type beyond "directory" and "link", and a .NET handle on a
// POSIX file takes an advisory lock, so the identity and the type are read by path with one libc call that follows
// links and opens nothing:
// - Linux: statx(2), which fills a struct of the same layout on every architecture, 32-bit ones included, and says in
//   stx_mask which fields it filled. A libc that does not export statx, or a kernel that answers ENOSYS, moves the
//   process to stat(2).
// - stat(2) (macOS, and Linux without statx): its layout differs by ABI, so only the 64-bit ones checked against the
//   headers are read. Anywhere else, every entry is Unreadable rather than a mis-parsed identity.
// Both layouts are read little-endian, so a big-endian process has no road either.
internal static partial class FileIdentity
{
    // statx(2) (uapi linux/stat.h, linux/fcntl.h): the struct's size and the offsets of the fields read, the two mask
    // bits asked for, and the directory a relative path is read from. The path is always absolute here.
    internal const int StatxBytes = 0x100;
    internal const int StatxMaskOffset = 0;          // __u32 stx_mask
    internal const int StatxModeOffset = 0x1C;       // __u16 stx_mode
    internal const int StatxInoOffset = 0x20;        // __u64 stx_ino
    internal const int StatxDevMajorOffset = 0x88;   // __u32 stx_dev_major
    internal const int StatxDevMinorOffset = 0x8C;   // __u32 stx_dev_minor
    internal const uint StatxType = 0x1;             // STATX_TYPE
    internal const uint StatxIno = 0x100;            // STATX_INO
    private const int AtFdCwd = -100;                // AT_FDCWD

    // st_mode's file-type mask and the two types read as FileKind.FileOrDirectory, the same values on Linux and Darwin.
    private const uint FileTypeMask = 0xF000;        // S_IFMT
    private const uint RegularFileType = 0x8000;     // S_IFREG
    private const uint DirectoryType = 0x4000;       // S_IFDIR

    // The stat(2) destination buffer: larger than any struct stat on a .NET-supported target.
    private const int StatBufferBytes = 256;

    // How this process reads an entry. Linux starts on statx and moves to stat once, the first time statx is missing;
    // a race between two first reads only repeats that move. The road never changes back, so every identity a process
    // compares was read the same way.
    private static volatile PosixRoad _road =
        !BitConverter.IsLittleEndian ? PosixRoad.None
        : OperatingSystem.IsLinux() ? PosixRoad.Statx
        : StatRoad();

    private enum PosixRoad
    {
        Statx,
        Stat,
        None,
    }

    /// <summary>
    /// The entry a successful statx filled into <paramref name="statx"/>: Unreadable unless stx_mask says both the type
    /// and the inode were filled; otherwise present, with the type from stx_mode and the identity (device, inode).
    /// </summary>
    internal static FileEntry ParseStatx(ReadOnlySpan<byte> statx)
    {
        var mask = BinaryPrimitives.ReadUInt32LittleEndian(statx[StatxMaskOffset..]);
        if ((mask & (StatxType | StatxIno)) != (StatxType | StatxIno))
            return FileEntry.Unreadable;

        // makedev's own packing differs by libc; any one-to-one packing of (major, minor) names the device.
        var device = ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(statx[StatxDevMajorOffset..]) << 32)
            | BinaryPrimitives.ReadUInt32LittleEndian(statx[StatxDevMinorOffset..]);
        var inode = BinaryPrimitives.ReadUInt64LittleEndian(statx[StatxInoOffset..]);
        return FileEntry.Present(KindOf(BinaryPrimitives.ReadUInt16LittleEndian(statx[StatxModeOffset..])), new FileId(device, inode));
    }

    private static FileEntry ReadPosix(string fullPath)
    {
        if (_road == PosixRoad.Statx && ReadStatx(fullPath) is { } entry)
            return entry;
        return _road == PosixRoad.Stat ? ReadStat(fullPath) : FileEntry.Unreadable;
    }

    // statx with flags 0 (links followed, the kernel's default sync), asking for the type and the inode. Null when this
    // process has no statx after all, having moved the process to stat.
    private static FileEntry? ReadStatx(string fullPath)
    {
        var buffer = new byte[StatxBytes];
        int result;
        try
        {
            result = Posix.RetryOnEintr(() => Statx(AtFdCwd, fullPath, 0, StatxType | StatxIno, buffer));
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            _road = StatRoad();
            return null;
        }

        if (result == 0)
            return ParseStatx(buffer);

        var errno = Marshal.GetLastPInvokeError();
        if (errno != Posix.Enosys)
            return EntryForError(errno);

        _road = StatRoad();
        return null;
    }

    // stat(2), read at the field offsets of the 64-bit ABIs checked against the headers. Linux LP64 (x86-64, arm64):
    // st_dev is a u64 at 0 and st_ino a u64 at 8, and the 32-bit st_mode is at 24 on x86-64 (st_nlink, 8 bytes, comes
    // first) and at 16 on arm64 (asm-generic stat). Darwin's 64-bit-inode stat: a 32-bit st_dev at 0, a 16-bit st_mode
    // at 4 and the u64 st_ino at 8. Every target here is little-endian.
    private static FileEntry ReadStat(string fullPath)
    {
        var buffer = new byte[StatBufferBytes];
        var darwinX64 = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.X64;
        int result;
        try
        {
            result = Posix.RetryOnEintr(() => darwinX64
                ? StatDarwinInode64(fullPath, buffer) // x86-64 macOS: the 64-bit-inode stat is a distinct symbol.
                : Stat(fullPath, buffer));            // arm64 macOS and 64-bit Linux: plain stat is 64-bit-inode / LP64.
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            // A libc with no plain stat export (glibc before 2.33 exports only __xstat).
            _road = PosixRoad.None;
            return FileEntry.Unreadable;
        }

        if (result != 0)
            return EntryForError(Marshal.GetLastPInvokeError());

        if (OperatingSystem.IsMacOS())
        {
            var darwinDevice = (ulong)BinaryPrimitives.ReadUInt32LittleEndian(buffer);
            return FileEntry.Present(
                KindOf(BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(4))),
                new FileId(darwinDevice, BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(8))));
        }

        var modeOffset = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? 24 : 16;
        return FileEntry.Present(
            KindOf(BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(modeOffset))),
            new FileId(BinaryPrimitives.ReadUInt64LittleEndian(buffer), BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(8))));
    }

    // The stat road where its layout is known: 64-bit Linux and macOS. Anywhere else there is no road.
    private static PosixRoad StatRoad() =>
        (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64
            ? PosixRoad.Stat
            : PosixRoad.None;

    // Only "no such entry" is an answer that the entry is missing; any other failure (EACCES, ELOOP, EIO...) leaves it
    // unknown.
    private static FileEntry EntryForError(int errno) =>
        errno is Posix.Enoent or Posix.Enotdir ? FileEntry.Missing : FileEntry.Unreadable;

    private static FileKind KindOf(uint mode) =>
        (mode & FileTypeMask) is RegularFileType or DirectoryType ? FileKind.FileOrDirectory : FileKind.Special;

    // statx(2): int statx(int dirfd, const char *pathname, int flags, unsigned int mask, struct statx *statxbuf).
    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Statx(int directory, string path, int flags, uint mask, [Out] byte[] statxBuffer);

    // stat(2) into a caller-provided buffer. On arm64 macOS and every 64-bit Linux the plain "stat" symbol is already the
    // 64-bit-inode / LP64 variant; x86-64 macOS keeps the legacy 32-bit-inode "stat" and exposes the 64-bit one as
    // "stat$INODE64", bound separately and only ever called on that ABI.
    [LibraryImport("libc", EntryPoint = "stat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Stat(string path, [Out] byte[] statBuffer);

    [LibraryImport("libc", EntryPoint = "stat$INODE64", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int StatDarwinInode64(string path, [Out] byte[] statBuffer);
}
