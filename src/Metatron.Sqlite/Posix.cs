using System.Runtime.InteropServices;
using System.Text;

namespace Metatron.Sqlite;

/// <summary>
/// The small POSIX (libc) surface this adapter calls directly: opening and closing a file descriptor, resolving a path
/// (realpath), the errno values those calls fail with, the open(2) flag values that differ by OS and architecture, an
/// EINTR retry loop, and the current user's id and home directory.
/// Centralized so a flag value or the retry loop is defined once, not copied per caller.
/// </summary>
internal static partial class Posix
{
    internal const int Eperm = 1;    // EPERM — 1 on Linux and Darwin alike.
    internal const int Enoent = 2;   // ENOENT — 2 on Linux and Darwin alike.
    internal const int Eintr = 4;    // EINTR — the value on Linux and Darwin alike.
    internal const int Eacces = 13;  // EACCES — 13 on Linux and Darwin alike.
    internal const int Eexist = 17;  // EEXIST — 17 on Linux and Darwin alike.
    internal const int Enotdir = 20; // ENOTDIR — 20 on Linux and Darwin alike.
    internal const int Enosys = 38;  // ENOSYS on Linux (asm-generic); read on Linux only, where statx may answer it.
    internal const int Esrch = 3;    // ESRCH: 3 on Linux and Darwin alike.
    internal const int Ebadf = 9;    // EBADF: 9 on Linux and Darwin alike.
    internal const int Erange = 34;  // ERANGE: 34 on Linux and Darwin alike.

    /// <summary>The first buffer size <see cref="GetPasswdHome"/> gives <c>getpwuid_r</c>, in bytes.</summary>
    internal const int PasswdBufferStart = 1024;

    /// <summary>The largest buffer <see cref="GetPasswdHome"/> gives <c>getpwuid_r</c>, in bytes; an entry that needs
    /// more throws.</summary>
    internal const int PasswdBufferCap = 1 << 20;

    // ENAMETOOLONG differs by OS: Darwin is 63 (sys/errno.h); Linux asm-generic is 36, which every .NET-supported Linux
    // arch inherits.
    internal static int Enametoolong => OperatingSystem.IsMacOS() ? 63 : 36;

    // ELOOP differs by OS: Darwin is 62 (sys/errno.h); Linux asm-generic is 40.
    internal static int Eloop => OperatingSystem.IsMacOS() ? 62 : 40;

    // PATH_MAX, the size of the buffer realpath(3) writes into: 4096 on Linux (linux/limits.h), 1024 on macOS
    // (sys/syslimits.h). One buffer of the larger size serves both.
    internal const int RealPathBufferBytes = 4096;

    internal const int ORdOnly = 0;  // O_RDONLY — 0 on every target.
    internal const int ORdwr = 2;    // O_RDWR — 2 on Linux and Darwin.

    // The open(2) flags below take their values from OpenFlags.For for the running OS and the process's architecture:
    // the process's, because the libc these imports bind is built for it.
    internal static int OCreat => CurrentOpenFlags.Create;

    internal static int ODirectory => CurrentOpenFlags.Directory;

    internal static int OCloexec => CurrentOpenFlags.CloseOnExec;

    private static OpenFlags CurrentOpenFlags => OpenFlags.For(CurrentOs, RuntimeInformation.ProcessArchitecture);

    // The first name in OpenFlags.KnownOs that OperatingSystem.IsOSPlatform accepts, else the OS description, which
    // OpenFlags.For refuses by name.
    private static readonly string CurrentOs =
        Array.Find(OpenFlags.KnownOs, OperatingSystem.IsOSPlatform) ?? RuntimeInformation.OSDescription;

    /// <summary>The O_CREAT, O_DIRECTORY and O_CLOEXEC values of one OS and architecture.</summary>
    internal readonly record struct OpenFlags(int Create, int Directory, int CloseOnExec)
    {
        /// <summary>The OS names <see cref="For"/> has values for, as <see cref="OperatingSystem.IsOSPlatform"/>
        /// spells them.</summary>
        internal static readonly string[] KnownOs = ["macos", "ios", "tvos", "maccatalyst", "linux", "android"];

        // xnu bsd/sys/fcntl.h.
        private static readonly OpenFlags Darwin = new(0x200, 0x100000, 0x1000000);

        // Linux include/uapi/asm-generic/fcntl.h.
        private static readonly OpenFlags Linux = new(0x40, 0x10000, 0x80000);

        // Linux arch/arm, arch/arm64 and arch/powerpc include/uapi/asm/fcntl.h.
        private static readonly OpenFlags LinuxArmOrPowerPc = Linux with { Directory = 0x4000 };

        /// <summary>The values for the OS named <paramref name="os"/> on <paramref name="architecture"/>.</summary>
        /// <exception cref="PlatformNotSupportedException">An OS outside <see cref="KnownOs"/>, or a Linux kernel on an
        /// architecture this table does not name.</exception>
        internal static OpenFlags For(string os, Architecture architecture) => os switch
        {
            "macos" or "ios" or "tvos" or "maccatalyst" => Darwin,
            "linux" or "android" => architecture switch
            {
                Architecture.X64 or Architecture.X86 or Architecture.S390x or Architecture.LoongArch64
                    or Architecture.RiscV64 => Linux,
                Architecture.Arm64 or Architecture.Arm or Architecture.Armv6 or Architecture.Ppc64le => LinuxArmOrPowerPc,
                _ => throw new PlatformNotSupportedException(
                    $"Metatron.Sqlite has no open(2) flag values for {os} on {architecture}, so it cannot open a file "
                    + "or directory through libc there."),
            },
            _ => throw new PlatformNotSupportedException(
                $"Metatron.Sqlite has no open(2) flag values for the OS '{os}', so it cannot open a file or directory "
                + "through libc there."),
        };
    }

    // Retries a libc call across EINTR (a signal interrupting a blocking syscall). Returns the first result that did not
    // fail with EINTR.
    internal static int RetryOnEintr(Func<int> call)
    {
        int result;
        do
        {
            result = call();
        }
        while (result < 0 && Marshal.GetLastPInvokeError() == Eintr);

        return result;
    }

    // The system's text for an errno, then the number, for an error message: "Permission denied (errno 13)".
    internal static string DescribeErrno(int errno) => $"{Marshal.GetPInvokeErrorMessage(errno)} (errno {errno})";

    // Whether an errno says this user lacks the permission (EACCES or EPERM), so permission advice fits it.
    internal static bool IsPermissionDenied(int errno) => errno is Eacces or Eperm;

    // open(2), the O_CREAT-free form (no mode argument — the mode is read only when O_CREAT is set, so a
    // caller that never creates a file uses this narrower, argument-free overload).
    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    internal static partial int Open(string pathname, int flags);

    // open(2) with O_CREAT and a mode, Linux only. open is variadic in C and the mode is a variadic argument. A fixed
    // three-argument P/Invoke passes it where a named argument goes; on Linux (x64 and arm64) the calling convention
    // passes a variadic integer argument in that same register, so the call is correct there. On Apple arm64 variadic
    // arguments go on the stack instead, and open would read a garbage mode. The only caller is the Linux keystore's
    // cross-process mint lock; the platform check keeps a future macOS caller from inheriting the mismatch silently.
    internal static int OpenCreate(string pathname, int flags, uint mode) =>
        OperatingSystem.IsLinux()
            ? OpenCreateLinux(pathname, flags, mode)
            : throw new PlatformNotSupportedException(
                "Posix.OpenCreate passes open(2)'s variadic mode as a fixed argument, which is correct only on Linux.");

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int OpenCreateLinux(string pathname, int flags, uint mode);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    internal static partial int Close(int fd);

    // realpath(3): the absolute path of `fullPath` with every symbolic link, "." and ".." in it resolved on disk, as the
    // kernel resolves them when it opens the path. Null when it fails, with the errno in `errno`: ENOENT when a part of
    // the path does not exist (a link to nothing included), ELOOP for a loop of links, EACCES for a folder this account
    // may not search.
    internal static unsafe string? RealPath(string fullPath, out int errno)
    {
        var buffer = stackalloc byte[RealPathBufferBytes];
        var resolved = OperatingSystem.IsMacOS() ? RealPathDarwin(fullPath, buffer) : RealPathPosix(fullPath, buffer);
        if (resolved is null)
        {
            errno = Marshal.GetLastPInvokeError();
            return null;
        }

        errno = 0;
        return Encoding.UTF8.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(resolved));
    }

    [LibraryImport("libc", EntryPoint = "realpath", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static unsafe partial byte* RealPathPosix(string path, byte* resolvedPath);

    // The macOS SDK binds realpath to this symbol (_stdlib.h: realpath(...) __DARWIN_EXTSN(realpath), and
    // __DARWIN_SUF_EXTSN is "$DARWIN_EXTSN" in sys/cdefs.h), so it is the one every C program calls.
    [LibraryImport("libc", EntryPoint = "realpath$DARWIN_EXTSN", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static unsafe partial byte* RealPathDarwin(string path, byte* resolvedPath);

    // getuid(2) always succeeds and sets no errno.
    [LibraryImport("libc", EntryPoint = "getuid")]
    internal static partial uint GetUid();

    /// <summary>
    /// The home directory the user database records for <paramref name="uid"/> (<c>pw_dir</c>), read with the re-entrant
    /// <c>getpwuid_r</c>, or <see langword="null"/> when the database has no entry for it. Linux only: the
    /// <c>struct passwd</c> layout read here is the Linux one.
    /// </summary>
    /// <exception cref="IOException">The lookup failed, or the entry does not fit in <see cref="PasswdBufferCap"/> bytes.</exception>
    /// <exception cref="PlatformNotSupportedException">Not running on Linux.</exception>
    internal static unsafe string? GetPasswdHome(uint uid)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Posix.GetPasswdHome reads the Linux struct passwd layout.");

        // getpwuid_r reports its error as its return value and leaves errno alone, so the return value is what is read.
        // 0 with a null result is "no entry"; so are ENOENT, ESRCH, EBADF and EPERM, which the Linux getpwuid_r manual
        // lists for a uid that is not found. ERANGE means the buffer is too small: it doubles,
        // up to PasswdBufferCap. pw_dir points into the buffer, so it is copied out before the buffer is freed; the buffer
        // is native memory, which the garbage collector never moves.
        var size = (nuint)PasswdBufferStart;
        while (true)
        {
            var buffer = (byte*)NativeMemory.Alloc(size);
            try
            {
                Passwd entry;
                Passwd* result;
                var error = GetPwUidR(uid, &entry, buffer, size, &result);
                switch (error)
                {
                    case 0:
                        return result is null ? null : Marshal.PtrToStringUTF8(entry.Dir) ?? "";
                    case Enoent or Esrch or Ebadf or Eperm:
                        return null;
                    case Eintr:
                        continue;
                    case Erange when size < PasswdBufferCap:
                        size *= 2;
                        continue;
                    case Erange:
                        throw new IOException($"The user database entry for user id {uid} does not fit in {PasswdBufferCap} bytes.");
                    default:
                        throw new IOException($"getpwuid_r failed for user id {uid} (error {error}).");
                }
            }
            finally
            {
                NativeMemory.Free(buffer);
            }
        }
    }

    // The Linux struct passwd (glibc and musl alike): pw_name, pw_passwd, pw_uid, pw_gid, pw_gecos, pw_dir, pw_shell.
    [StructLayout(LayoutKind.Sequential)]
    private struct Passwd
    {
        public IntPtr Name;
        public IntPtr Password;
        public uint Uid;
        public uint Gid;
        public IntPtr Gecos;
        public IntPtr Dir;
        public IntPtr Shell;
    }

    [LibraryImport("libc", EntryPoint = "getpwuid_r")]
    private static unsafe partial int GetPwUidR(uint uid, Passwd* pwd, byte* buf, nuint buflen, Passwd** result);
}
