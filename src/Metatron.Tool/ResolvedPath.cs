using Metatron.Sqlite;

namespace Metatron.Tool;

// The path the file system reaches for a spelling, in one canonical form, so that two spellings of one file compare equal
// as strings. That is the only way to recognise a file that does not exist yet, such as a sidecar SQLite has not created.
//
// The operating system answers, not a walk of our own: realpath(3) on Linux and macOS, and on Windows the final path of
// an open handle (GetFinalPathNameByHandleW, WindowsFileSystem.FinalPath). Each resolves every symbolic link, junction and
// mounted folder the way the kernel does when it opens the path, and more than a walk of link targets can see: realpath
// takes /var to /private/var on macOS (MEASURED, macOS 26), and the handle's final path resolves a junction to a volume
// GUID path, a subst drive and an 8.3 short name (MEASURED, Windows 11: a folder reached through a junction to
// \\?\Volume{...}\ and through its short name both gave the same final path). An earlier version walked the link
// targets itself and read a junction to a volume GUID path as a relative path, so it missed a sidecar named through a
// mounted folder.
//
// Both calls need the path to exist, and a sidecar usually does not. So the path's deepest existing folder is resolved and
// the rest is appended as spelled: every folder on the way to a sidecar exists, because the database's folder does, so
// only the last name can be missing. A path whose folder is missing cannot be written, and a folder the system will not
// resolve (no permission to pass through it) cannot be written into either.
//
// The one step taken by hand: when the last name is a link whose target does not exist (a dangling link), no system call
// resolves it, yet a write through it creates the target. So the link's target is read and resolved in turn, up to
// MaxLinkHops links. A relative target is applied as each system applies it: on Linux and macOS to the folder the link
// is in, physically (path_resolution(7); realpath resolves the joined path the same way); on Windows to the folder as
// spelled, before any junction in it is followed (MEASURED, Windows 11: through L\J\rl, with J a junction to A\B and rl a
// relative link to ..\landed.txt, a write created L\landed.txt, not A\landed.txt).
//
// "." and ".." in the spelling itself are removed first, by Path.GetFullPath, because .NET does the same before it opens a
// path: MEASURED (macOS 26, .NET 10), File.WriteAllText and new FileStream given "link/../f", with link -> real/sub, both
// wrote "f" beside the link, not in "real". The export writes its output through those APIs.
//
// The form: on Windows a local volume is named by its volume GUID path and a share by \\?\UNC\server\share, whatever drive
// letter, mounted folder, subst drive or device prefix the spelling used, so no prefix needs removing; on Linux and macOS
// the absolute path with no link in it. What stays unresolved: a macOS firmlink (/System/Volumes/Data/private/var is
// /private/var; realpath keeps it, MEASURED), and a second name for a share (\\localhost\C$ for C:\). For an output that
// exists, the caller's file-identity check covers these.
internal static class ResolvedPath
{
    // How many dangling links one resolution follows before it keeps the rest as spelled (a loop). No system follows more:
    // Linux gives up after 40 (path_resolution(7)), macOS after 32 (MAXSYMLINKS, sys/param.h), and Windows allows 63
    // reparse points in a path (Microsoft Learn, "Reparse Points"). A loop cannot be opened, so the export then fails.
    private const int MaxLinkHops = 63;

    /// <summary>The resolved spelling of <paramref name="path"/> (see the type's comment).</summary>
    public static string Of(string path)
    {
        var spelled = Path.GetFullPath(path);
        for (var hops = 0; ; hops++)
        {
            if (Canonical(spelled) is { } whole)
                return whole;

            var folder = Path.GetDirectoryName(spelled);
            var name = Path.GetFileName(spelled);
            if (folder is null || name.Length == 0)
                return spelled; // A root the system cannot open, such as a drive with no disk: nothing can be written there.

            var next = hops < MaxLinkHops ? DanglingLinkTarget(spelled, folder) : null;
            if (next is null)
                return Path.Join(CanonicalFolder(folder), name);
            spelled = next;
        }
    }

    // The canonical form of an existing file or folder (see the type's comment); null when it does not exist or the system
    // will not resolve it.
    private static string? Canonical(string fullPath) =>
        OperatingSystem.IsWindows() ? WindowsFileSystem.FinalPath(fullPath) : RealPath(fullPath);

    // The canonical form of `folder`: its deepest ancestor the system resolves, with the rest of the names appended as
    // spelled. `folder` itself when not even its root resolves.
    private static string CanonicalFolder(string folder)
    {
        var missing = new Stack<string>();
        for (var current = folder; current is not null; current = Path.GetDirectoryName(current))
        {
            if (Canonical(current) is { } resolved)
            {
                while (missing.TryPop(out var name))
                    resolved = Path.Join(resolved, name);
                return resolved;
            }

            missing.Push(Path.GetFileName(current));
        }

        return folder;
    }

    // The path a write through the link at `linkPath` reaches, when `linkPath` is a link; null when it is not one or cannot
    // be read. `folder` is the link's folder as spelled.
    private static string? DanglingLinkTarget(string linkPath, string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            if (WindowsFileSystem.ReadLink(linkPath) is not { } link)
                return null;
            return link.IsRelative
                ? Path.GetFullPath(link.Path, WindowsFileSystem.NormalisableSpelling(folder))
                : Path.GetFullPath(link.Path);
        }

        string? target;
        try
        {
            target = new FileInfo(linkPath).LinkTarget; // readlink(2): the target exactly as the link records it.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        // Joined as recorded, "." and ".." included: realpath then applies them physically, as the kernel does.
        return target is null ? null : target.StartsWith('/') ? target : folder + "/" + target;
    }

    // realpath(3); null when a component is missing, a loop, a refusal, or no realpath at all.
    private static string? RealPath(string fullPath)
    {
        try
        {
            return Posix.RealPath(fullPath, out _);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return null; // A platform build with no realpath: the spelling is compared unresolved.
        }
    }
}
