namespace Metatron.Sqlite;

// The spellings of a Windows path that name a file by something other than its ordinary drive or UNC spelling, and
// what each one means for SQLite. Shared by the store (SqliteConnectionFactory, NetworkFilesystem) and the inspector
// (Metatron.Tool's SqliteOsLayer), so the library and the tool apply one rule. Pure string work: nothing here touches
// the disk.
//
// - A verbatim path, \\?\C:\dir\file or \\?\UNC\server\share\file, hands the path after the prefix to the file system
//   as written, without the normalisation Windows applies to an ordinary path (removing a trailing dot or space from a
//   name, resolving "." and ".."). SQLite normalises it anyway, on its own layer and on SQLite3MultipleCiphers' layer
//   alike. MEASURED (SQLite 3.53.0 in SQLite3MultipleCiphers 2.3.3): \\?\C:\x\folder.\events.db opened
//   C:\x\folder\events.db, another file, because the ordinary spelling drops the dot.
// - A device path, \\.\name, names the Windows device namespace. Windows normalises it like an ordinary path, so a
//   device path to a drive (\\.\C:\dir\file) names the same file as C:\dir\file.
internal static class WindowsPathSpelling
{
    /// <summary>The prefix of a Windows verbatim path, <c>\\?\</c>.</summary>
    internal const string VerbatimPrefix = @"\\?\";

    /// <summary>The prefix of a Windows verbatim UNC path, <c>\\?\UNC\</c>, followed by <c>server\share\...</c>.</summary>
    internal const string VerbatimUncPrefix = @"\\?\UNC\";

    /// <summary>The prefix of a Windows device path, <c>\\.\</c>.</summary>
    internal const string DevicePrefix = @"\\.\";

    /// <summary>
    /// The ordinary spelling of a verbatim drive or UNC path (<c>\\?\C:\...</c> is <c>C:\...</c>,
    /// <c>\\?\UNC\server\share\...</c> is <c>\\server\share\...</c>), before any normalisation; null for any other path,
    /// including a verbatim path to something other than a drive or a share (<c>\\?\Volume{...}\</c>).
    /// </summary>
    internal static string? OrdinarySpelling(string path)
    {
        if (path.StartsWith(VerbatimUncPrefix, StringComparison.OrdinalIgnoreCase))
            return @"\\" + path[VerbatimUncPrefix.Length..];

        if (!path.StartsWith(VerbatimPrefix, StringComparison.Ordinal))
            return null;

        var rest = path[VerbatimPrefix.Length..];
        return IsDriveRooted(rest) ? rest : null;
    }

    /// <summary>
    /// On Windows, for a verbatim drive or UNC path whose ordinary spelling Windows normalises to another path: that
    /// other path, which is the file SQLite would open. Null on any other system, for any other path, and for a verbatim
    /// path that names exactly the file its ordinary spelling names.
    /// </summary>
    internal static string? OtherFileSqliteWouldOpen(string path)
    {
        if (!OperatingSystem.IsWindows() || OrdinarySpelling(path) is not { } plain)
            return null;

        var normalised = Path.GetFullPath(plain);
        return string.Equals(normalised, plain, StringComparison.Ordinal) ? null : normalised;
    }

    /// <summary>
    /// The drive path a verbatim or device path names (<c>\\?\C:\dir\file</c> and <c>\\.\C:\dir\file</c> both name
    /// <c>C:\dir\file</c>); null for any other path. A verbatim or device path to a share (<c>\\?\UNC\...</c>) or to
    /// something that is not a drive letter is not a drive path.
    /// </summary>
    internal static string? DrivePath(string path)
    {
        if (!path.StartsWith(VerbatimPrefix, StringComparison.Ordinal) && !path.StartsWith(DevicePrefix, StringComparison.Ordinal))
            return null;

        var rest = path[VerbatimPrefix.Length..]; // both prefixes are four characters long
        return IsDriveRooted(rest) ? rest : null;
    }

    // "C:\" at the start: a drive letter, a colon and a separator.
    private static bool IsDriveRooted(ReadOnlySpan<char> path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';
}
