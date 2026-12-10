using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Metatron.Sqlite;
using Microsoft.Win32.SafeHandles;

namespace Metatron.Tool;

// The two questions ResolvedPath asks Windows itself: which file or folder does a path reach (the final path of an open
// handle), and what does a link record (its reparse point). Both open the entry with no access rights at all, which
// needs no permission to read or write it and never meets a sharing mode or a lock another process holds.
[SupportedOSPlatform("windows")]
internal static partial class WindowsFileSystem
{
    // GetFinalPathNameByHandleW's volume forms (fileapi.h). VOLUME_NAME_GUID names a local volume by its one volume GUID
    // path, whatever drive letters or mounted folders it also has; VOLUME_NAME_DOS names it by a drive letter, and is the
    // only form a network share has (MEASURED, Windows 11: VOLUME_NAME_GUID fails with ERROR_PATH_NOT_FOUND for
    // \\localhost\C$\Windows and VOLUME_NAME_DOS gives \\?\UNC\localhost\C$\Windows).
    private const uint VolumeNameDos = 0x0;
    private const uint VolumeNameGuid = 0x1;

    // FSCTL_GET_REPARSE_POINT (winioctl.h), and the largest reparse point there is: MAXIMUM_REPARSE_DATA_BUFFER_SIZE,
    // 16 KiB (Microsoft Learn, "Reparse Points": the data "cannot exceed 16 kilobytes").
    private const uint FsctlGetReparsePoint = 0x000900A8;
    private const int MaximumReparseDataBufferSize = 16 * 1024;

    // The two reparse tags that are links (ntifs.h), and SYMLINK_FLAG_RELATIVE ([MS-FSCC] 2.1.2.4).
    private const uint ReparseTagSymbolicLink = 0xA000000C;
    private const uint ReparseTagMountPoint = 0xA0000003;
    private const uint SymbolicLinkFlagRelative = 0x1;

    // The NT spelling of the Win32 device namespace: a reparse point's substitute name "\??\C:\x" is "\\?\C:\x".
    private const string NtDosDevicesPrefix = @"\??\";

    /// <summary>
    /// The path Windows reaches for <paramref name="fullPath"/>, an existing file or folder: every junction, mounted
    /// folder, symbolic link and 8.3 short name resolved, as GetFinalPathNameByHandleW reports it for the open handle.
    /// A local volume is named by its volume GUID path (<c>\\?\Volume{...}\</c>), a network share by
    /// <c>\\?\UNC\server\share\</c>. Null when the entry does not exist or cannot be opened.
    /// </summary>
    internal static string? FinalPath(string fullPath)
    {
        using var handle = WindowsFileHandle.Open(fullPath, WindowsFileHandle.NoAccess, WindowsFileHandle.FlagBackupSemantics);
        if (handle.IsInvalid)
            return null;
        return FinalPathOf(handle, VolumeNameGuid) ?? FinalPathOf(handle, VolumeNameDos);
    }

    /// <summary>
    /// What the symbolic link or junction at <paramref name="fullPath"/> records, as Windows follows it: its substitute
    /// name. Null when the entry is not a link, does not exist, or cannot be read.
    /// </summary>
    /// <remarks>
    /// Why not FileSystemInfo.LinkTarget: it does not return what Windows follows for every link. MEASURED (Windows 11,
    /// .NET 10): for a junction to <c>\\?\Volume{...}\</c> it returned <c>Volume{...}\</c>, which reads as a relative
    /// path; for symbolic links to <c>\\?\Volume{...}\x</c> and <c>\\localhost\C$\x</c> it returned
    /// <c>\?\Volume{...}\x</c> and <c>\localhost\C$\x</c>. A relative target named <c>Volume{...}\x</c> gave the same
    /// string as the junction's, so no rewriting of that string can tell the two apart; the reparse point's own flag can.
    /// </remarks>
    internal static unsafe LinkTarget? ReadLink(string fullPath)
    {
        using var handle = WindowsFileHandle.Open(
            fullPath, WindowsFileHandle.NoAccess, WindowsFileHandle.FlagBackupSemantics | WindowsFileHandle.FlagOpenReparsePoint);
        if (handle.IsInvalid)
            return null;

        var buffer = new byte[MaximumReparseDataBufferSize];
        uint written;
        bool read;
        fixed (byte* output = buffer)
            read = DeviceIoControl(handle, FsctlGetReparsePoint, 0, 0, output, (uint)buffer.Length, out written, 0);
        if (!read)
            return null; // ERROR_NOT_A_REPARSE_POINT for an ordinary entry, or a refusal: not a link the walk can follow.

        return ParseLink(buffer.AsSpan(0, (int)written));
    }

    // REPARSE_DATA_BUFFER ([MS-FSCC] 2.1.2.2, 2.1.2.4 and 2.1.2.5), all fields little-endian:
    //   0  ReparseTag (4)  4 ReparseDataLength (2)  6 Reserved (2)
    //   8  SubstituteNameOffset (2)  10 SubstituteNameLength (2)  12 PrintNameOffset (2)  14 PrintNameLength (2)
    //   symbolic link: 16 Flags (4), PathBuffer from 20;  mount point (a junction): PathBuffer from 16.
    // The offsets and lengths are in bytes from PathBuffer, in UTF-16. The substitute name is the one Windows follows; the
    // print name is only for display. Any other tag (a cloud placeholder, a deduplicated file) is not a link.
    private static LinkTarget? ParseLink(ReadOnlySpan<byte> data)
    {
        if (data.Length < 16)
            return null;

        var tag = BinaryPrimitives.ReadUInt32LittleEndian(data);
        int pathBuffer;
        bool relative;
        if (tag == ReparseTagSymbolicLink && data.Length >= 20)
        {
            pathBuffer = 20;
            relative = (BinaryPrimitives.ReadUInt32LittleEndian(data[16..]) & SymbolicLinkFlagRelative) != 0;
        }
        else if (tag == ReparseTagMountPoint)
        {
            pathBuffer = 16;
            relative = false;
        }
        else
        {
            return null;
        }

        var offset = BinaryPrimitives.ReadUInt16LittleEndian(data[8..]);
        var length = BinaryPrimitives.ReadUInt16LittleEndian(data[10..]);
        if (length == 0 || pathBuffer + offset + length > data.Length)
            return null; // A malformed reparse point: follow nothing rather than a garbled name.

        var substitute = MemoryMarshal.Cast<byte, char>(data.Slice(pathBuffer + offset, length)).ToString();
        return relative ? new LinkTarget(substitute, IsRelative: true) : new LinkTarget(Win32Spelling(substitute), IsRelative: false);
    }

    // An absolute substitute name is an NT path. "\??\" is the NT name of the Win32 device namespace, so "\??\C:\x",
    // "\??\UNC\server\share\x" and "\??\Volume{...}\x" are \\?\C:\x, \\?\UNC\server\share\x and \\?\Volume{...}\x; any
    // other NT path ("\Device\...") is reached from Win32 through \\?\GLOBALROOT. The result is then spelled so that
    // Path.GetFullPath normalises it: a drive or UNC path in its ordinary spelling, anything else under \\.\, which .NET
    // and Windows normalise, where \\?\ is taken verbatim (MEASURED, .NET 10: GetFullPath(@"\\.\Volume{...}\a\..\b") is
    // \\.\Volume{...}\b, and GetFullPath(@"\\?\C:\a\..\b") is unchanged).
    private static string Win32Spelling(string ntPath)
    {
        var win32 = ntPath.StartsWith(NtDosDevicesPrefix, StringComparison.Ordinal)
            ? WindowsPathSpelling.VerbatimPrefix + ntPath[NtDosDevicesPrefix.Length..]
            : WindowsPathSpelling.VerbatimPrefix + "GLOBALROOT" + ntPath;
        return NormalisableSpelling(win32);
    }

    /// <summary>
    /// <paramref name="path"/> in a spelling Path.GetFullPath normalises: a verbatim drive or UNC path in its ordinary
    /// spelling, any other verbatim path (<c>\\?\Volume{...}\</c>) under the device prefix <c>\\.\</c>, which names the
    /// same object; any other path unchanged.
    /// </summary>
    internal static string NormalisableSpelling(string path)
    {
        if (WindowsPathSpelling.OrdinarySpelling(path) is { } ordinary)
            return ordinary;
        return path.StartsWith(WindowsPathSpelling.VerbatimPrefix, StringComparison.Ordinal)
            ? WindowsPathSpelling.DevicePrefix + path[WindowsPathSpelling.VerbatimPrefix.Length..]
            : path;
    }

    // GetFinalPathNameByHandleW returns the length it wrote, without the terminating NUL; or, when the buffer is too small,
    // the size it needs, with the NUL; or 0 on failure. One retry with the size it asked for covers every path.
    private static unsafe string? FinalPathOf(SafeFileHandle handle, uint volumeForm)
    {
        var buffer = new char[512];
        for (var attempt = 0; attempt < 2; attempt++)
        {
            uint length;
            fixed (char* output = buffer)
                length = GetFinalPathNameByHandle(handle, output, (uint)buffer.Length, volumeForm);
            if (length == 0)
                return null;
            if (length < buffer.Length)
                return new string(buffer, 0, (int)length);
            buffer = new char[length];
        }

        return null;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandle(SafeFileHandle file, char* filePath, uint filePathLength, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool DeviceIoControl(
        SafeFileHandle device, uint ioControlCode, nint inBuffer, uint inBufferSize, byte* outBuffer, uint outBufferSize,
        out uint bytesReturned, nint overlapped);

    /// <summary>What a link records: an absolute Win32 path, or a path relative to the folder that holds the link.</summary>
    /// <param name="Path">The target.</param>
    /// <param name="IsRelative">Whether <paramref name="Path"/> is relative to the link's folder.</param>
    internal readonly record struct LinkTarget(string Path, bool IsRelative);
}
