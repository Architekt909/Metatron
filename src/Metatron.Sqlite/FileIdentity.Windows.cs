using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Metatron.Sqlite;

// Windows. A file's identity is FILE_ID_INFO (GetFileInformationByHandleEx, class FileIdInfo): the volume serial
// number and a 128-bit file id. The 64-bit index of BY_HANDLE_FILE_INFORMATION is not unique on ReFS, so it is never
// read. A volume without 128-bit ids (FAT, exFAT, some shares) answers no FILE_ID_INFO, and the entry is present with
// no identity: no shorter id stands in for it. The entry is opened asking only to read its attributes, which meets no
// sharing mode another process holds.
internal static partial class FileIdentity
{
    // FILE_ID_INFO (winbase.h; [MS-FSCC] 2.4.30 FileIdInformation): a ULONGLONG VolumeSerialNumber, then FILE_ID_128, a
    // BYTE[16]. Read as raw bytes at these offsets, because a .NET struct with a UInt128 field aligns it to 16.
    internal const int FileIdInfoBytes = 24;
    internal const int FileIdInfoVolumeOffset = 0;
    internal const int FileIdInfoFileIdOffset = 8;

    private const int FileIdInfoClass = 18;     // FILE_INFO_BY_HANDLE_CLASS.FileIdInfo (minwinbase.h)
    private const uint FileTypeDisk = 1;        // FILE_TYPE_DISK (fileapi.h, GetFileType)
    private const uint FileTypeChar = 2;        // FILE_TYPE_CHAR
    private const uint FileTypePipe = 3;        // FILE_TYPE_PIPE
    private const int ErrorFileNotFound = 2;    // ERROR_FILE_NOT_FOUND (winerror.h)
    private const int ErrorPathNotFound = 3;    // ERROR_PATH_NOT_FOUND
    private const int ErrorInvalidName = 123;   // ERROR_INVALID_NAME: a name with a character no entry can have, such as <
    private const int ErrorBadPathname = 161;   // ERROR_BAD_PATHNAME

    /// <summary>
    /// The identity in a FILE_ID_INFO of <see cref="FileIdInfoBytes"/> bytes, or null when its file id is 0 or all ones,
    /// which mean the file system has no 128-bit id for the file ([MS-FSCC] 2.1.10 and its note 10).
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="fileIdInfo"/> is shorter than FILE_ID_INFO.</exception>
    internal static FileId? FromFileIdInfo(ReadOnlySpan<byte> fileIdInfo)
    {
        if (fileIdInfo.Length < FileIdInfoBytes)
            throw new ArgumentException($"FILE_ID_INFO is {FileIdInfoBytes} bytes; {fileIdInfo.Length} were given.", nameof(fileIdInfo));

        var file = BinaryPrimitives.ReadUInt128LittleEndian(fileIdInfo[FileIdInfoFileIdOffset..]);
        if (file == UInt128.Zero || file == UInt128.MaxValue)
            return null;
        return new FileId(BinaryPrimitives.ReadUInt64LittleEndian(fileIdInfo[FileIdInfoVolumeOffset..]), file);
    }

    // CreateFileW follows links (no FILE_FLAG_OPEN_REPARSE_POINT). GetFileType runs first, because
    // GetFileInformationByHandleEx is not for a pipe handle; only a disk entry is asked for its FILE_ID_INFO.
    [SupportedOSPlatform("windows")]
    private static unsafe FileEntry ReadWindows(string fullPath)
    {
        using var handle = WindowsFileHandle.Open(fullPath, WindowsFileHandle.ReadAttributes, WindowsFileHandle.FlagBackupSemantics);
        if (handle.IsInvalid)
        {
            // A name the system refuses as invalid has no entry, and no write can create one there either.
            return Marshal.GetLastPInvokeError() is ErrorFileNotFound or ErrorPathNotFound or ErrorInvalidName or ErrorBadPathname
                ? FileEntry.Missing
                : FileEntry.Unreadable;
        }

        switch (GetFileType(handle))
        {
            case FileTypeDisk:
                break;
            case FileTypeChar or FileTypePipe:
                return FileEntry.Present(FileKind.Special, id: null);
            default:
                return FileEntry.Unreadable;
        }

        // Three ULONGLONGs: FILE_ID_INFO's size, at the 8-byte alignment of its first field.
        var fileIdInfo = stackalloc ulong[FileIdInfoBytes / sizeof(ulong)];
        if (!GetFileInformationByHandleEx(handle, FileIdInfoClass, (byte*)fileIdInfo, FileIdInfoBytes))
            return FileEntry.Present(FileKind.FileOrDirectory, id: null);
        return FileEntry.Present(FileKind.FileOrDirectory, FromFileIdInfo(new ReadOnlySpan<byte>(fileIdInfo, FileIdInfoBytes)));
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetFileType(SafeFileHandle file);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetFileInformationByHandleEx(
        SafeFileHandle file, int fileInformationClass, byte* fileInformation, uint bufferSize);
}
