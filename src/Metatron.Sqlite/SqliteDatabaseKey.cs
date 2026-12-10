using System.Security.Cryptography;

namespace Metatron.Sqlite;

/// <summary>
/// Builds the password for an encrypted store's <see cref="SqliteDatabaseOptions.Password"/> from an existing key
/// (Metatron ADR-0100). The password is derived by the composition before the store exists, so
/// <see cref="SqliteDatabaseOptions.NeverMintKeys"/> cannot stop a mint made while deriving it. A reader that must never
/// create key material derives the password here instead of through <see cref="IKeyProvider.GetOrCreateKey"/>.
/// </summary>
public static class SqliteDatabaseKey
{
    /// <summary>
    /// Returns the database password derived from the key already stored under <paramref name="keyName"/>, creating
    /// nothing. The encoding is the established one (<c>Convert.ToHexString</c> of the key bytes, upper-case hex), the same
    /// a composition produces with <c>Convert.ToHexString(provider.GetOrCreateKey(name))</c>, so a database written under
    /// that composition opens with this password.
    /// </summary>
    /// <param name="keyProvider">A provider that can look up an existing key.</param>
    /// <param name="keyName">The consumer's name for the database key.</param>
    /// <param name="databasePath">The database file path, named in the failure when the key does not exist.</param>
    /// <param name="sizeInBytes">The key's size in bytes; 32 by default, as the store's own keys are.</param>
    /// <returns>The password, to assign to <see cref="SqliteDatabaseOptions.Password"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="keyProvider"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="keyName"/> or <paramref name="databasePath"/> is null or empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sizeInBytes"/> is zero or negative.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="keyProvider"/> cannot look up a key.</exception>
    /// <exception cref="StoreKeyMissingException">No key exists under that name.</exception>
    /// <exception cref="CryptographicException">The keystore could not be asked (locked or unreachable), or the stored key
    /// is damaged or has the wrong size.</exception>
    public static string GetExistingPassword(IKeyProvider keyProvider, string keyName, string databasePath, int sizeInBytes = KeyMaterial.DefaultKeyBytes)
    {
        ArgumentNullException.ThrowIfNull(keyProvider);
        ArgumentException.ThrowIfNullOrEmpty(keyName);
        ArgumentException.ThrowIfNullOrEmpty(databasePath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sizeInBytes);

        var policy = StoreKeyPolicy.ExistingOnly(databasePath);
        policy.RequireLookup(keyProvider, nameof(keyProvider));

        // The policy returns a copy this method owns, so it can be zeroed once the hex string is made. Upper-case hex is
        // the encoding the existing compositions use; SQLite3MultipleCiphers derives the page key from the password's
        // characters, so any other spelling of the same bytes would be a different password.
        var key = policy.Acquire(keyProvider, keyName, sizeInBytes);
        try
        {
            return Convert.ToHexString(key);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
