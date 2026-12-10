using System.Security.Cryptography;
using System.Text;

namespace Metatron.Sqlite;

/// <summary>
/// Shared fail-closed guard for key material read back from an OS keystore (Metatron ADR-0014). A stored key of
/// the wrong length must be refused: a truncated, replaced, or corrupt entry would otherwise silently weaken the
/// HMAC/AES strength the rest of the stack assumes. Every provider in this package (DPAPI, the unprotected key file,
/// the macOS Keychain, libsecret) and the key cache route their read-back through <see cref="RequireLength"/>, so a
/// corrupt key is refused identically wherever it came from.
/// </summary>
internal static class KeyMaterial
{
    /// <summary>
    /// The key length every <see cref="IKeyProvider"/> implementation in this package defaults
    /// <c>sizeInBytes</c> to, mirroring <see cref="IKeyProvider.GetOrCreateKey"/>'s own default.
    /// </summary>
    internal const int DefaultKeyBytes = 32;

    // The share mode of a key-file read: read and delete, never write. On Windows an open that shares delete succeeds
    // beside a handle that holds delete access but not write access and shares read, and an open that does not share
    // write fails beside a handle that holds write access.
    internal const FileShare KeyFileShare = FileShare.Read | FileShare.Delete;

    /// <summary>
    /// Returns every byte of the key file at <paramref name="path"/>, read through an unbuffered
    /// <see cref="FileStream"/> opened by path with <see cref="KeyFileShare"/>. Unbuffered, the bytes go straight into
    /// the returned array, so no stream buffer holds a second copy of them.
    /// </summary>
    internal static byte[] ReadKeyFile(string path)
    {
        using var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = KeyFileShare,
            BufferSize = 0, // 0 disables the stream's own buffer
        });

        // Sized from the open file's length and filled whole: ReadExactly throws EndOfStreamException when the file
        // ends first, so the array never holds a zeroed tail in place of the file's bytes. An empty file gives an
        // empty array.
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    // Maps a logical key name to the file base name a file-backed provider (DPAPI, the unprotected key file) stores it
    // under, so the two agree. A name that is already a valid file name on this OS ("metatron-chain",
    // "metatron-payload-master", a consumer "db") passes through unchanged, so existing keys are never orphaned. A name
    // carrying a character this OS forbids in a file name (the per-scope key-encryption key
    // "metatron-scope-kek:<scope>" holds a ':' on Windows, ADR-0061/0076) maps to "mtkek-" plus the lowercase SHA-256
    // of the name: the logical name every layer above sees is unchanged, and the file on disk is always valid. No key
    // can already exist under such a name, since creating one always failed, so hashing it orphans nothing. The
    // "mtkek-" prefix cannot collide with a pass-through name, which is never the hash of itself.
    internal static string FileNameFor(string name) =>
        name.AsSpan().IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            ? "mtkek-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))
            : name;

    /// <summary>
    /// Reads the key file at <paramref name="path"/> without creating anything, for the read-only lookup (ADR-0100).
    /// Returns <see langword="null"/> only when the operating system reports that the file, or its folder, does not
    /// exist, and the entry at <paramref name="path"/> is not a link. Any other failure (access denied, the file held by
    /// another process without read sharing, a disk or share that is unavailable, a link through which no file was found)
    /// throws <see cref="CryptographicException"/>, because the keystore then could not say whether the key exists.
    /// <see cref="File.Exists(string)"/> cannot be used here: it answers false for a file it is merely not allowed to
    /// see, which would report a denied key as an absent one.
    /// </summary>
    /// <exception cref="CryptographicException">The file exists or may exist, but could not be read.</exception>
    internal static byte[]? ReadKeyFileIfPresent(string path, string keyName)
    {
        try
        {
            return ReadKeyFile(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // A not-found proves absence only for the path itself. When the entry at the path is a link, the not-found is
            // about its target, which may be a file on a volume that is not mounted: the key may be there. On Windows such a
            // link reports a folder-not-found when the target's folder is missing, so both not-found roads ask first.
            AbsenceDoubt? doubt;
            try
            {
                doubt = LinkAt(new FileInfo(path)) is { } link
                    ? new AbsenceDoubt(AbsenceDoubtKind.KeyFileIsLink, path, Cause: null, link)
                    : null;
            }
            catch (Exception examine) when (examine is IOException or UnauthorizedAccessException)
            {
                doubt = new AbsenceDoubt(AbsenceDoubtKind.Unexaminable, path, examine);
            }

            // Not a link: a file-not-found is genuine absence, and a folder-not-found is absence only when the walk proves
            // the key folder was never created.
            doubt ??= ex is DirectoryNotFoundException ? ProveFolderMissing(path) : null;
            return doubt is null ? null : throw CannotRead(path, keyName, doubt, (IOException)ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Denied access, a sharing violation or a failed device: the key may be there. Reporting absence would
            // hide the real problem and could send a caller off to provision a replacement key.
            throw new CryptographicException(
                $"Could not read the key file for '{keyName}' at '{path}': {ex.Message} Whether the key exists is "
                + "unknown, so this fails closed. Fix the access (permissions, a process holding the file, an "
                + "unavailable disk or share) and retry.", ex);
        }
    }

    // Words the read's error for each way the key's absence went unproven.
    private static CryptographicException CannotRead(string path, string keyName, AbsenceDoubt doubt, IOException notFound) =>
        doubt.Kind switch
        {
            AbsenceDoubtKind.KeyFileIsLink when doubt.Link!.LeadsNowhere => new CryptographicException(
                $"Could not read the key file for '{keyName}' at '{path}': it is a symbolic link to '{doubt.Link.Target}', "
                + "and that target could not be reached at the check (it is missing, on a volume that is not mounted, denied "
                + "to this account, or part of a link loop). The key may still exist there. Failing closed rather than "
                + "reporting the key absent; mount or restore the target, or give this account access to it, or remove the "
                + "link if the key is truly gone, and retry.", notFound),
            AbsenceDoubtKind.KeyFileIsLink => new CryptographicException(
                $"Could not read the key file for '{keyName}' at '{path}': it is a symbolic link to '{doubt.Link!.Target}', "
                + "the read found no file through it, and the target was present at the check, so the link or its target "
                + "changed during the read and whether the key exists is unknown. Failing closed; retry.", notFound),
            AbsenceDoubtKind.Unexaminable => new CryptographicException(
                $"Could not read the key file for '{keyName}' at '{path}': '{doubt.Path}' could not be examined ({doubt.Cause!.Message}). "
                + "Whether the key exists is unknown. Failing closed; fix the access or the device and retry.", doubt.Cause),
            AbsenceDoubtKind.NotDirectory => new CryptographicException(
                $"Could not read the key file for '{keyName}' at '{path}': '{doubt.Path}' exists but is not a directory, so the "
                + "key directory is misconfigured and whether the key exists is unknown. Failing closed; point the provider "
                + "at a directory, or remove what is at that path.", notFound),
            AbsenceDoubtKind.FolderPresent => new CryptographicException(
                $"Could not read the key file for '{keyName}' at '{path}': its folder was reported missing but exists now, "
                + "so whether the key exists is unknown. Failing closed; retry.", notFound),
            _ => new CryptographicException(
                $"Could not read the key file for '{keyName}' at '{path}': no part of the path exists, so its volume is not "
                + "available and whether the key exists is unknown. Failing closed; mount the volume and retry.", notFound),
        };

    /// <summary>
    /// Decides whether a folder-not-found for <paramref name="path"/> proves the key folder was never created. Returns
    /// <see langword="null"/> when the key folder is missing and the nearest existing directory above it is a real
    /// directory; otherwise the reason it is not proven. Windows gives the same folder-not-found when a part of the path
    /// is a regular file, and when a drive or share is not mounted, and in both whether the key exists is unknown. So the
    /// walk goes up to the nearest ancestor that exists: a directory above the key folder proves absence; the key folder
    /// itself existing (the not-found is contradicted), anything that is not a directory, a link whose target leads
    /// nowhere, an ancestor that cannot be examined, or no ancestor at all (the volume itself is gone) does not.
    /// </summary>
    internal static AbsenceDoubt? ProveFolderMissing(string path)
    {
        var keyFolder = Path.GetDirectoryName(Path.GetFullPath(path));
        for (var ancestor = keyFolder; ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
        {
            FileAttributes attributes;
            PathLink? link;
            try
            {
                attributes = File.GetAttributes(ancestor);
                link = attributes.HasFlag(FileAttributes.ReparsePoint) ? LinkAt(new DirectoryInfo(ancestor)) : null;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                continue; // this level is missing too; look one level up
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new AbsenceDoubt(AbsenceDoubtKind.Unexaminable, ancestor, ex);
            }

            // A link whose target is gone says nothing about the key; the volume it pointed at may simply be unmounted.
            if (!attributes.HasFlag(FileAttributes.Directory) || link is { LeadsNowhere: true })
                return new AbsenceDoubt(AbsenceDoubtKind.NotDirectory, ancestor, Cause: null);

            // The key folder itself is a directory now, so it was not missing when the caller looked; nothing is proven.
            return ancestor == keyFolder ? new AbsenceDoubt(AbsenceDoubtKind.FolderPresent, ancestor, Cause: null) : null;
        }

        return new AbsenceDoubt(AbsenceDoubtKind.NoAncestor, Path: null, Cause: null);
    }

    /// <summary>
    /// Returns the link at <paramref name="entry"/>'s path, or <see langword="null"/> when nothing is there or the entry
    /// is not a link. The entry's attributes are read first, without opening it; only a link's recorded target and where
    /// it leads are read after that, and no file's contents are. A missing path is ruled out first, because its
    /// attributes read as -1 (every flag set, the reparse-point flag included). A link whose recorded target cannot be
    /// read throws, as an entry that cannot be examined. The target is then followed to its end: the entry that exists
    /// there is the final target; when the chain reaches nothing that exists, or cannot be followed (a link loop, no
    /// permission), the link leads nowhere, because neither proves anything about what it pointed at.
    /// </summary>
    /// <exception cref="IOException">The entry could not be examined, or it is a link whose target could not be
    /// read.</exception>
    /// <exception cref="UnauthorizedAccessException">The entry could not be examined, or it is a link whose target could
    /// not be read.</exception>
    internal static PathLink? LinkAt(FileSystemInfo entry)
    {
        entry.Refresh();
        if (!entry.Exists && (int)entry.Attributes == -1)
            return null;

        if (!entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return null;

        // LinkTarget answers null both for a reparse point that is not a link (a cloud-file placeholder, a deduplicated
        // file) and for a link whose target it could not read. ResolveLinkTarget tells them apart: it returns null only
        // for the first and throws for the second, so an unreadable link is never taken for "not a link".
        var target = entry.LinkTarget;
        if (target is null)
        {
            if (entry.ResolveLinkTarget(returnFinalTarget: false) is not { } immediate)
                return null;

            target = immediate.FullName; // the link became readable between the two reads
        }

        string? finalTarget;
        try
        {
            finalTarget = entry.ResolveLinkTarget(returnFinalTarget: true) is { Exists: true } final ? final.FullName : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            finalTarget = null;
        }

        return new PathLink(entry.FullName, target, finalTarget);
    }

    /// <summary>
    /// Returns <paramref name="key"/> unchanged when its length is exactly <paramref name="expectedBytes"/>;
    /// otherwise throws <see cref="CryptographicException"/> naming <paramref name="source"/>. Fail-closed: a
    /// wrong-length key is refused, never silently used at reduced strength.
    /// </summary>
    internal static byte[] RequireLength(byte[] key, int expectedBytes, string source)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != expectedBytes)
        {
            throw new CryptographicException(
                $"{source} returned {key.Length} bytes but {expectedBytes} were expected: refusing a corrupt or "
                + "truncated key (it would silently weaken encryption). Restore the key from a backup.");
        }

        return key;
    }
}
