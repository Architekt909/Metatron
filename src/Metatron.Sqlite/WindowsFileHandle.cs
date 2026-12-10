using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Metatron.Sqlite;

// Opens a Windows file or folder to ask a question about the entry itself, such as its identity, its final path or the
// link it records. The open shares everything and opens an existing entry only, so it never meets a sharing mode or a
// lock another process holds, and never creates a file.
[SupportedOSPlatform("windows")]
internal static partial class WindowsFileHandle
{
    // CreateFileW arguments (fileapi.h, winnt.h). FILE_FLAG_BACKUP_SEMANTICS is what lets CreateFileW open a folder;
    // with no access rights, or only FILE_READ_ATTRIBUTES, it needs no backup privilege. FILE_FLAG_OPEN_REPARSE_POINT
    // opens a link itself instead of its target.
    internal const uint NoAccess = 0;
    internal const uint ReadAttributes = 0x80;              // FILE_READ_ATTRIBUTES
    internal const uint ShareEverything = 0x1 | 0x2 | 0x4;  // FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE
    internal const uint OpenExisting = 3;                   // OPEN_EXISTING
    internal const uint FlagBackupSemantics = 0x02000000;   // FILE_FLAG_BACKUP_SEMANTICS
    internal const uint FlagOpenReparsePoint = 0x00200000;  // FILE_FLAG_OPEN_REPARSE_POINT

    /// <summary>
    /// Opens the existing entry at <paramref name="fullPath"/>, sharing everything, with <paramref name="access"/> and
    /// <paramref name="flags"/>. An invalid handle when it cannot be opened; the caller reads why from
    /// <see cref="Marshal.GetLastPInvokeError"/>.
    /// </summary>
    internal static SafeFileHandle Open(string fullPath, uint access, uint flags) =>
        CreateFile(ExtendedSpelling(fullPath), access, ShareEverything, 0, OpenExisting, flags, 0);

    // A full path in the verbatim spelling, which CreateFileW accepts at any length; an ordinary spelling is limited to
    // MAX_PATH unless the machine has opted in to long paths. .NET's own file APIs add the same prefix to a long path
    // (PathInternal.EnsureExtendedPrefix). The path is already normalised (Path.GetFullPath, or a final path Windows
    // returned), so the verbatim spelling names the same entry. A path already under \\?\ or \\.\ is left as it is.
    internal static string ExtendedSpelling(string fullPath)
    {
        if (fullPath.StartsWith(WindowsPathSpelling.VerbatimPrefix, StringComparison.Ordinal)
            || fullPath.StartsWith(WindowsPathSpelling.DevicePrefix, StringComparison.Ordinal))
        {
            return fullPath;
        }

        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
            return WindowsPathSpelling.VerbatimUncPrefix + fullPath[2..];
        return Path.IsPathFullyQualified(fullPath) ? WindowsPathSpelling.VerbatimPrefix + fullPath : fullPath;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode, nint securityAttributes, uint creationDisposition, uint flagsAndAttributes, nint templateFile);
}
