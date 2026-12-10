using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Metatron.Sqlite;

/// <summary>
/// Windows <see cref="IKeyProvider"/> backed by DPAPI (<see cref="ProtectedData"/>, current-user scope).
/// Each key is a fresh CSPRNG value stored as a DPAPI-protected blob under a per-name file; the raw key
/// never touches disk in the clear (Metatron ADR-0001 / ADR-0006). This provider is Windows-only; on macOS
/// use <see cref="MacKeychainKeyProvider"/> and on Linux <see cref="LibsecretKeyProvider"/> — both ship in
/// this package (ADR-0014).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiKeyProvider : IRevocableKeyProvider, IKeyLookup
{
    private readonly string _directory;

    /// <summary>Creates a provider that stores protected key blobs under <paramref name="directory"/>.</summary>
    /// <exception cref="PlatformNotSupportedException">Not running on Windows. DPAPI
    /// (<see cref="ProtectedData"/>) is Windows-only, so — like the macOS Keychain and Linux libsecret peers —
    /// this fails loud at construction off-Windows rather than succeeding and then throwing deep inside DPAPI
    /// at the first key access.</exception>
    public DpapiKeyProvider(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("DpapiKeyProvider requires Windows (it protects keys with DPAPI/ProtectedData).");
        _directory = directory;
    }

    /// <inheritdoc/>
    /// <remarks>GetOrCreateKey creates a missing key folder and mints a new key whenever no key file is found there, so a
    /// key folder whose volume is not mounted can receive a new key; an existing deployment should open with the lookup
    /// that refuses an absent key (<see cref="TryGetKey"/>, which <see cref="SqliteDatabaseOptions.NeverMintKeys"/>
    /// uses).</remarks>
    public byte[] GetOrCreateKey(string name, int sizeInBytes = KeyMaterial.DefaultKeyBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sizeInBytes);

        var path = Path.Combine(_directory, KeyMaterial.FileNameFor(name) + ".key");
        try
        {
            DurableFileSystem.CreateDirectoryDurably(_directory);

            // Durable, atomic, first-writer-wins (ADR-0079): the key is the root of recoverability (ADR-0001), so a key
            // this call creates is handed back only once its entry is durable, and a live key is never overwritten.
            return KeyFileMint.GetOrCreate(
                path,
                () =>
                {
                    var key = RandomNumberGenerator.GetBytes(sizeInBytes);
                    // Current-user scope ties the blob to the Windows account that minted it, matching this provider's
                    // per-user threat model; no additional entropy, because the key file's own path already identifies
                    // the key, and entropy would only be one more secret this provider would have to keep (ADR-0014).
                    var blob = ProtectedData.Protect(key, optionalEntropy: null, DataProtectionScope.CurrentUser);
                    return new KeyFileMint.MintedKey(blob, key);
                },
                blob => UnprotectAndValidate(blob, sizeInBytes, path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // This provider fails closed with a CryptographicException, the file system's refusal inside.
            throw new CryptographicException(
                $"Could not create or read the DPAPI-protected key file '{path}': {ex.Message} No key was "
                + "handed back. Failing closed; fix the folder's access or the device and retry.", ex);
        }
    }

    /// <inheritdoc/>
    public bool CanLookUp => true;

    /// <inheritdoc/>
    /// <remarks>Reads the blob without creating the key folder or a file (ADR-0100). Absence is what the operating
    /// system reports for this exact path, never an existence check, so a denied or held file is not reported as
    /// absent; a key file that is a link through which no file was found throws, naming the link and its target. A
    /// damaged or foreign-user blob throws, exactly as on <see cref="GetOrCreateKey"/>.</remarks>
    public bool TryGetKey(string name, int sizeInBytes, [NotNullWhen(true)] out byte[]? key)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sizeInBytes);

        var path = Path.Combine(_directory, KeyMaterial.FileNameFor(name) + ".key");
        var blob = KeyMaterial.ReadKeyFileIfPresent(path, name);
        if (blob is null)
        {
            key = null;
            return false;
        }

        key = UnprotectAndValidate(blob, sizeInBytes, path);
        return true;
    }

    // Unprotect a stored blob and refuse a key of the wrong length: DPAPI already rejects a tampered blob,
    // but an explicit length check fails closed if a key ever unprotects to the wrong size rather than silently
    // weakening encryption.
    private static byte[] UnprotectAndValidate(byte[] stored, int sizeInBytes, string path)
    {
        byte[] key;
        try
        {
            key = ProtectedData.Unprotect(stored, optionalEntropy: null, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException ex)
        {
            // DPAPI's own message names neither the key file nor the cause. Two causes are common: the blob is damaged
            // (truncated or altered on disk), or it was protected by a different Windows user or machine, since DPAPI
            // ties a blob to the account (and, without CRYPTPROTECT_LOCAL_MACHINE, the machine) that created it. The
            // error code does not reliably tell them apart, so the message names both.
            throw new CryptographicException(
                $"Could not unprotect the DPAPI key blob at '{path}': the file is damaged, or it was protected by a " +
                "different Windows user or machine (only the user, and machine, that created it can unprotect it). " +
                "Restore the key from a backup, or run as that user.", ex);
        }

        return KeyMaterial.RequireLength(key, sizeInBytes, $"The DPAPI key blob at '{path}'");
    }

    /// <inheritdoc/>
    public bool CanRevoke => true;

    /// <inheritdoc/>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null or empty.</exception>
    /// <exception cref="CryptographicException">The protected key file could not be deleted, it is a link, or its
    /// folder's absence could not be proven (it may still be recoverable: failing closed rather than reporting a revoke
    /// that did not happen).</exception>
    /// <remarks>Returns when the file was deleted, when the operating system reports this exact file absent, or when its
    /// folder is proven never created: the key folder is missing and a directory above it exists
    /// (<see cref="KeyMaterial.ProveFolderMissing"/>). A key file that is a link is refused and left in place, because
    /// deleting the link would leave whatever its target holds. So before the delete, <see cref="KeyMaterial.LinkAt"/>
    /// reads the entry's own attributes and, for a link, its target; a missing entry still goes on to the delete, and an
    /// entry it cannot examine is refused.</remarks>
    public void RevokeKey(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        var path = Path.Combine(_directory, KeyMaterial.FileNameFor(name) + ".key");
        try
        {
            // File.Delete removes a link, not its target, so a key file that is a link is refused before any delete. A
            // missing entry is no link, and an entry that cannot be examined falls to the refusal below.
            if (KeyMaterial.LinkAt(new FileInfo(path)) is { } link)
                throw CannotRevoke(name, path, new AbsenceDoubt(AbsenceDoubtKind.KeyFileIsLink, path, Cause: null, link), notFound: null);

            // File.Delete returns for a missing file in an existing folder, so a key that is already gone is a clean
            // no-op.
            File.Delete(path);
        }
        catch (DirectoryNotFoundException ex)
        {
            var doubt = KeyMaterial.ProveFolderMissing(path);
            if (doubt is not null)
                throw CannotRevoke(name, path, doubt, ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Fail closed: a revoke that could not delete the key file must surface as a typed, actionable
            // error, never a raw OS exception or a silent success (the key, and the data it wraps, may
            // still be recoverable).
            throw new CryptographicException(
                $"Could not revoke (delete) the DPAPI-protected key file for '{name}'; the key may still be recoverable. Failing closed.", ex);
        }
    }

    // Words the revoke's error for each way the key's erasure went unproven.
    private static CryptographicException CannotRevoke(string name, string path, AbsenceDoubt doubt, DirectoryNotFoundException? notFound)
    {
        var (finding, remedy) = doubt.Kind switch
        {
            // The file to delete is the one at the end of the link chain: an intermediate link is not the key.
            AbsenceDoubtKind.KeyFileIsLink when doubt.Link!.FinalTarget is { } final => (
                $"it is a symbolic link to '{doubt.Link.Target}', whose link chain ends at the file '{final}', and deleting the "
                + "link would leave that file in place.",
                $"if '{final}' holds the key, delete that file; then remove the link and retry the revoke."),
            AbsenceDoubtKind.KeyFileIsLink => (
                $"it is a symbolic link to '{doubt.Link!.Target}', whose link chain could not be followed to a file now (a target "
                + "that is missing, on a volume that is not mounted, denied, or a link loop), and deleting the link would leave "
                + "whatever the chain ends at in place.",
                "mount the target's volume if it is missing, then follow every link from the key file to the final file; if that "
                + "file holds the key, delete it, not an intermediate link; then remove the link and retry the revoke."),
            AbsenceDoubtKind.Unexaminable => (
                $"'{doubt.Path}' could not be examined ({doubt.Cause!.Message}), so whether the key still exists is unknown.",
                "fix the access or the device and retry."),
            AbsenceDoubtKind.NotDirectory => (
                $"'{doubt.Path}' exists but is not a directory, so the key folder is misconfigured and whether the key still exists is unknown.",
                "point the provider at a directory, or remove what is at that path, and retry."),
            AbsenceDoubtKind.FolderPresent => (
                $"its folder '{doubt.Path}' was reported missing but exists now, so whether the key still exists is unknown.",
                "retry the revoke."),
            _ => (
                "no part of the path exists, so its volume is not available and whether the key still exists is unknown.",
                "mount the volume and retry."),
        };
        return new CryptographicException(
            $"Could not revoke the DPAPI-protected key file for '{name}' at '{path}': {finding} The key may still be "
            + $"recoverable. Failing closed; {remedy}", doubt.Cause ?? notFound);
    }
}
