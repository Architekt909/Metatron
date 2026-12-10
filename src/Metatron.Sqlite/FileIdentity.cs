namespace Metatron.Sqlite;

/// <summary>
/// Decides whether two paths name the same underlying file by the operating system's own file identity, not by a
/// string compare (Metatron ADR-0075). The answer has three values, because the identity cannot always be read: a
/// FAT or exFAT volume, or a share that does not report one, has none, and "could not tell" must never read as
/// "different".
/// </summary>
/// <remarks>
/// A file's identity is its volume and its file id: on Windows the volume serial number and the 128-bit file id of
/// FILE_ID_INFO (the 64-bit index of BY_HANDLE_FILE_INFORMATION is not unique on ReFS), on Linux and macOS the device
/// and the inode. Two names with the same identity are one file, hard links included, so the answer follows each file
/// system's own case rule: a case-insensitive volume (NTFS, default APFS) folds "Log.db" and "log.db" onto one file, a
/// case-sensitive one (typical ext4) keeps them apart. The path is reached with its links followed, and no read takes
/// a lock: POSIX reads by path (stat, statx), and Windows opens a handle that asks only to read attributes.
/// </remarks>
internal static partial class FileIdentity
{
    /// <summary>
    /// The entry <paramref name="path"/> reaches, with every link followed: missing, present (its kind and, where the
    /// system reports one, its identity), or unreadable. Never throws for an answer of the operating system.
    /// </summary>
    internal static FileEntry Read(string path) =>
        OperatingSystem.IsWindows() ? ReadWindows(Path.GetFullPath(path)) : ReadPosix(Path.GetFullPath(path));

    /// <summary>
    /// Whether two entries are one file: Different when either is missing (a name with no entry is not an existing
    /// file); by identity when both are present with one; Unknown otherwise.
    /// </summary>
    internal static FileSameness Compare(FileEntry a, FileEntry b)
    {
        if (a.State == FileEntryState.Missing || b.State == FileEntryState.Missing)
            return FileSameness.Different;

        if (a is { State: FileEntryState.Present, Id: { } idA } && b is { State: FileEntryState.Present, Id: { } idB })
            return idA == idB ? FileSameness.Same : FileSameness.Different;

        return FileSameness.Unknown;
    }

    /// <summary>
    /// Whether <paramref name="pathA"/> and <paramref name="pathB"/> name one file. An exact string match is the same
    /// file with no disk read; otherwise each path is read with <paramref name="readEntry"/> (<see cref="Read"/> in
    /// production) and compared by <see cref="Compare(FileEntry, FileEntry)"/>.
    /// </summary>
    internal static FileSameness Compare(string pathA, string pathB, Func<string, FileEntry> readEntry) =>
        string.Equals(pathA, pathB, StringComparison.Ordinal)
            ? FileSameness.Same
            : Compare(readEntry(pathA), readEntry(pathB));
}

/// <summary>Whether two paths name one file (<see cref="FileIdentity.Compare(string, string, Func{string, FileEntry})"/>).</summary>
internal enum FileSameness
{
    /// <summary>The two paths reach one file.</summary>
    Same,

    /// <summary>The two paths reach two files, or one of them reaches none.</summary>
    Different,

    /// <summary>The identity of one of them cannot be read, so the answer is not known.</summary>
    Unknown,
}

/// <summary>What the operating system says about a path (<see cref="FileIdentity.Read"/>).</summary>
internal enum FileEntryState
{
    /// <summary>
    /// No entry: ENOENT or ENOTDIR on Linux and macOS; ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND, ERROR_INVALID_NAME or
    /// ERROR_BAD_PATHNAME on Windows.
    /// </summary>
    Missing,

    /// <summary>An entry, whose kind is known.</summary>
    Present,

    /// <summary>Any other answer, or no way to ask on this system: whether an entry exists is not known.</summary>
    Unreadable,
}

/// <summary>The kind of a present entry.</summary>
internal enum FileKind
{
    /// <summary>A regular file or a directory: S_IFREG or S_IFDIR on Linux and macOS, FILE_TYPE_DISK on Windows.</summary>
    FileOrDirectory,

    /// <summary>
    /// Anything else: a device, a pipe or a socket (any other POSIX type, or FILE_TYPE_CHAR and FILE_TYPE_PIPE).
    /// </summary>
    Special,
}

/// <summary>
/// A file's identity. On Windows the volume serial number and the 128-bit file id; on Linux and macOS the device and
/// the inode. One process reads every identity the same way, so two values always compare like with like.
/// </summary>
internal readonly record struct FileId(ulong Volume, UInt128 File);

/// <summary>
/// One answer of <see cref="FileIdentity.Read"/>. <see cref="Kind"/> means something only when the entry is present;
/// <see cref="Id"/> is null when the entry is present but the system reports no identity for it (FAT, exFAT, a share
/// without FILE_ID_INFO, or a file id the system marks as none).
/// </summary>
internal readonly record struct FileEntry(FileEntryState State, FileKind Kind, FileId? Id)
{
    /// <summary>No entry at the path.</summary>
    internal static FileEntry Missing { get; } = new(FileEntryState.Missing, default, null);

    /// <summary>Whether an entry exists at the path is not known.</summary>
    internal static FileEntry Unreadable { get; } = new(FileEntryState.Unreadable, default, null);

    /// <summary>An entry of <paramref name="kind"/>, with its identity when the system reports one.</summary>
    internal static FileEntry Present(FileKind kind, FileId? id) => new(FileEntryState.Present, kind, id);
}
