namespace Metatron.Sqlite;

/// <summary>
/// Why a not-found from the file system did not prove that a key is absent (<see cref="KeyMaterial.ReadKeyFileIfPresent"/>,
/// <see cref="KeyMaterial.ProveFolderMissing"/>), or why a revoke could not prove it gone.
/// </summary>
internal enum AbsenceDoubtKind
{
    /// <summary>The entry at <see cref="AbsenceDoubt.Path"/> could not be examined (access denied, a failed device).</summary>
    Unexaminable,

    /// <summary>The nearest existing ancestor of the key folder is not a directory, or is a link whose target is gone.</summary>
    NotDirectory,

    /// <summary>No part of the path exists: its volume is not available.</summary>
    NoAncestor,

    /// <summary>
    /// The key folder itself exists, which contradicts the folder-not-found (a volume that came back, or a folder
    /// another process created since).
    /// </summary>
    FolderPresent,

    /// <summary>
    /// The key file is a link (<see cref="AbsenceDoubt.Link"/>): a lookup that found no file through it cannot tell a
    /// missing key from a target it could not reach, and a revoke that deleted it would leave the target in place.
    /// </summary>
    KeyFileIsLink,
}

/// <summary>
/// The reason a key's absence is unproven: its <see cref="Kind"/>; the <see cref="Path"/> it is about (the nearest
/// existing ancestor of the key folder, the key folder itself for <see cref="AbsenceDoubtKind.FolderPresent"/>, the key
/// file for <see cref="AbsenceDoubtKind.KeyFileIsLink"/> and for an unexaminable key file, null for
/// <see cref="AbsenceDoubtKind.NoAncestor"/>); the exception that examining it threw (only for
/// <see cref="AbsenceDoubtKind.Unexaminable"/>); and the link (only for <see cref="AbsenceDoubtKind.KeyFileIsLink"/>).
/// </summary>
internal sealed record AbsenceDoubt(AbsenceDoubtKind Kind, string? Path, Exception? Cause, PathLink? Link = null);

/// <summary>
/// A file system entry that is a link (<see cref="KeyMaterial.LinkAt"/>): its <see cref="Path"/>, the <see cref="Target"/>
/// it records (as written, so possibly relative, and possibly another link), and the <see cref="FinalTarget"/>: the full
/// path of the entry that exists at the end of the link chain at the check, or null when the chain reached nothing that
/// exists (<see cref="LeadsNowhere"/>: missing, denied, or a link loop).
/// </summary>
internal sealed record PathLink(string Path, string Target, string? FinalTarget)
{
    /// <summary>Whether the link chain reached nothing that exists at the check.</summary>
    public bool LeadsNowhere => FinalTarget is null;
}
