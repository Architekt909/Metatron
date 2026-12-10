using System.Security.Cryptography;
using Metatron.Sqlite;

namespace Metatron.Tests.Fakes;

/// <summary>
/// A portable in-memory keystore for the lookup tests (Metatron ADR-0100), reached through a real
/// <see cref="DelegateKeyProvider"/>. <see cref="Mints"/> counts keys created by the minting path, so a test can prove the
/// lookup path created none, and <see cref="Fetches"/> counts every request for a key on either path. Like a real
/// provider it hands out its own array by reference, so a store that zeroed what it was given would corrupt the vault,
/// and it can be told to fail the next lookup, to stand in for a locked keystore.
/// </summary>
internal sealed class LookupVault
{
    private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);

    public int Mints { get; private set; }

    public int Fetches { get; private set; }

    /// <summary>Set to make the next lookup throw this once, as a locked or unreachable keystore does.</summary>
    public Exception? FailNextLookup { get; set; }

    public IReadOnlyCollection<string> Names => [.. _keys.Keys];

    public DelegateKeyProvider Provider() => new(Resolve, Revoke, Lookup);

    public DelegateKeyProvider ProviderWithoutDestroy() => new(Resolve, destroy: null, Lookup);

    public DelegateKeyProvider ProviderWithoutLookup() => new(Resolve, Revoke);

    public bool Has(string name) => _keys.ContainsKey(name);

    public void Put(string name, byte[] key) => _keys[name] = key;

    public byte[] Array(string name) => _keys[name];

    public void Remove(string name) => _keys.Remove(name);

    private byte[] Resolve(string name, int size)
    {
        Fetches++;
        if (!_keys.TryGetValue(name, out var key))
        {
            key = RandomNumberGenerator.GetBytes(size);
            _keys[name] = key;
            Mints++;
        }

        return key;
    }

    // Revoking a name already gone is a clean no-op (ADR-0061).
    private void Revoke(string name) => _keys.Remove(name);

    private byte[]? Lookup(string name, int size)
    {
        Fetches++;
        if (FailNextLookup is { } failure)
        {
            FailNextLookup = null;
            throw failure;
        }

        return _keys.GetValueOrDefault(name);
    }
}
