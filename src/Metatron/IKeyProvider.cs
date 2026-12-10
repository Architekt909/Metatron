namespace Metatron;

/// <summary>
/// Supplies secret key material (the database encryption key, HMAC keys) from a secure OS-backed store,
/// minting a fresh random key on first use. The key never enters the event log or the diagnostic trace
/// (Metatron ADR-0001). Implementations back this with the OS keychain / DPAPI / libsecret.
/// </summary>
/// <remarks>
/// <para>
/// Two obligations every implementation keeps, because the log depends on them for its whole life:
/// </para>
/// <list type="bullet">
/// <item><description><b>Determinism per name.</b> The same name returns the same key for the life of the log.
/// A different key under a known name makes every row it protects unreadable or unverifiable.</description></item>
/// <item><description><b>Fail closed.</b> When the key cannot be read or stored (the keystore is locked,
/// unreachable, or refuses), throw; never substitute a fresh or default key. The shipped OS-keystore providers
/// throw a <see cref="System.Security.Cryptography.CryptographicException"/>.</description></item>
/// </list>
/// <para>
/// <b>Buffer ownership.</b> The returned array may be the provider's own cached buffer, shared with every other
/// caller of the same name. A caller that needs to zero or change key bytes copies them first and works on its
/// copy; zeroing the returned array itself would destroy the key for everyone else.
/// </para>
/// </remarks>
public interface IKeyProvider
{
    /// <summary>
    /// Returns the key bytes stored under <paramref name="name"/>, creating and persisting a new
    /// cryptographically-random key of <paramref name="sizeInBytes"/> bytes on first use.
    /// <paramref name="sizeInBytes"/> is the size a new key is minted with. For an existing key, implementations
    /// differ: the in-memory test provider returns it as stored, while an OS-keystore provider may refuse a stored
    /// key of another size as corrupt. Ask for the same size under a name every time.
    /// </summary>
    /// <exception cref="System.Security.Cryptography.CryptographicException">The shipped OS-keystore providers
    /// throw this when the key cannot be read or stored; see the fail-closed obligation in the remarks.</exception>
    byte[] GetOrCreateKey(string name, int sizeInBytes = 32);
}
