namespace Metatron.Sqlite;

/// <summary>
/// How a store obtains a named key (Metatron ADR-0100): the historical get-or-create, or existing-only under
/// <see cref="SqliteDatabaseOptions.NeverMintKeys"/>. One type, so every key the store touches goes through one rule:
/// the open and the lazy per-scope key-encryption-key paths cannot disagree about whether minting is allowed.
/// </summary>
internal sealed class StoreKeyPolicy
{
    /// <summary>The historical behaviour: <see cref="IKeyProvider.GetOrCreateKey"/> mints on first use.</summary>
    internal static readonly StoreKeyPolicy MintOnFirstUse = new(existingOnlyStorePath: null);

    private readonly string? _existingOnlyStorePath;

    private StoreKeyPolicy(string? existingOnlyStorePath) => _existingOnlyStorePath = existingOnlyStorePath;

    /// <summary>
    /// A policy that never creates a key and reports an absent one against <paramref name="storePath"/>, as messages show
    /// it (<see cref="FileNamedDataSource.ForMessage"/>).
    /// </summary>
    internal static StoreKeyPolicy ExistingOnly(string storePath) => new(FileNamedDataSource.ForMessage(storePath));

    /// <summary>
    /// Fails loud when this policy is existing-only and <paramref name="provider"/> cannot look up a key. Run at open so a
    /// misconfiguration surfaces there, not at the first read that reaches a key. Never a fallback to minting.
    /// A null provider has nothing to refuse (that key type is simply not in use).
    /// </summary>
    internal void RequireLookup(IKeyProvider? provider, string parameterName)
    {
        if (_existingOnlyStorePath is null || provider is null or IKeyLookup { CanLookUp: true })
            return;

        throw new InvalidOperationException(
            $"NeverMintKeys is in force for '{_existingOnlyStorePath}' (set directly, or implied by ReadOnly), but the {parameterName} ({provider.GetType().Name}) cannot look up an " +
            "existing key: it does not implement IKeyLookup, or its CanLookUp is false. Opening it would have to create " +
            "keys. Use a provider that supports lookup (the shipped providers do; a DelegateKeyProvider needs its lookup " +
            "delegate), or leave NeverMintKeys off (Metatron ADR-0100).");
    }

    /// <summary>
    /// Returns a copy of the named key that the caller owns and may zero (ADR-0038: a provider may return its own cached
    /// array by reference, so its return value is never zeroed or kept directly). Under the existing-only policy, a key
    /// that does not exist throws <see cref="StoreKeyMissingException"/>; a keystore that could not be asked throws its
    /// own <see cref="System.Security.Cryptography.CryptographicException"/>, never reported as absent.
    /// </summary>
    internal byte[] Acquire(IKeyProvider provider, string name, int sizeInBytes)
    {
        if (_existingOnlyStorePath is null)
            return (byte[])provider.GetOrCreateKey(name, sizeInBytes).Clone();

        // Cast rather than IKeyLookup-typed parameters: the provider's capability is a run-time fact, checked at open
        // through RequireLookup, and a decorator can only report it at run time.
        var lookup = (IKeyLookup)provider;
        return lookup.TryGetKey(name, sizeInBytes, out var key)
            ? (byte[])key.Clone()
            : throw new StoreKeyMissingException(name, _existingOnlyStorePath);
    }
}
