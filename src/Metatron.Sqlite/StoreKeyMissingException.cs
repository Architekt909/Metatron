using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace Metatron.Sqlite;

/// <summary>
/// Thrown when a store (or a consumer resolving its database password) needs a key that does not exist, and it was told
/// never to create one (<see cref="SqliteDatabaseOptions.NeverMintKeys"/>, <see cref="SqliteDatabaseKey.GetExistingPassword"/>,
/// Metatron ADR-0100). Nothing was created. The message and <see cref="KeyName"/> name the key, never its bytes, and never
/// the database password. Derives from <see cref="CryptographicException"/>, the type every "could not obtain the key"
/// failure in this package already has, so a <c>catch</c> written for a locked or unreachable keystore still catches it.
/// </summary>
[SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
    Justification = "Deliberate: this exception must always carry the key name and the store path, the two facts a consumer "
        + "needs to act on it (mirrors StoreOpenException and RevocationNotSupportedException).")]
public sealed class StoreKeyMissingException : CryptographicException
{
    /// <summary>Creates the failure for the key named <paramref name="keyName"/> and the store at <paramref name="storePath"/>.</summary>
    public StoreKeyMissingException(string keyName, string storePath)
        : base(
            $"The key '{keyName}' that the store at '{FileNamedDataSource.ForMessage(storePath)}' needs does not exist in the key provider, and this open " +
            "may only read existing keys, so nothing was created. Restore the key from a backup or provision it on this " +
            "machine, or open the store as the user or on the machine that holds it. Creating a new key under this name " +
            "would not read or verify this log; it would only replace the key the log was written with.")
    {
        KeyName = keyName;
        StorePath = FileNamedDataSource.ForMessage(storePath);
    }

    /// <summary>The name of the missing key (for example <c>metatron-chain</c> or <c>metatron-scope-kek:pii</c>).</summary>
    public string KeyName { get; }

    /// <summary>The store or database path that needed the key, as the message shows it: a SQLite <c>file:</c> URI up to its query or fragment, then <c>?...</c>.</summary>
    public string StorePath { get; }
}
