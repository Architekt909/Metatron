using System.Security.Cryptography;
using System.Text;
using Metatron.Sqlite;

namespace Metatron.Tests.Fakes;

/// <summary>
/// A deterministic, salt-keyed in-memory key-management double: every (salt, name) derives a fixed key, so two vaults
/// with DIFFERENT salts give DIFFERENT key material (old versus new) while a fresh vault with the SAME salt reproduces
/// the keys (so a re-keyed ledger reopens). A revocable provider can destroy a key, after which the name stops
/// resolving (so a revoked key-encryption key fails loudly).
/// </summary>
internal sealed class TestKeyVault(string salt)
{
    private readonly Dictionary<string, byte[]> _live = new(StringComparer.Ordinal);
    private readonly HashSet<string> _revoked = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public IKeyProvider NonRevocable() => new DelegateKeyProvider(Resolve);

    public IKeyProvider Revocable() => new DelegateKeyProvider(Resolve, Destroy);

    private byte[] Resolve(string name, int sizeInBytes)
    {
        lock (_gate)
        {
            if (_revoked.Contains(name))
                throw new InvalidOperationException($"key '{name}' was revoked");
            if (!_live.TryGetValue(name, out var key))
            {
                key = Derive(salt, name, sizeInBytes);
                _live[name] = key;
            }

            return (byte[])key.Clone();
        }
    }

    private void Destroy(string name)
    {
        lock (_gate)
        {
            _live.Remove(name);
            _revoked.Add(name);
        }
    }

    private static byte[] Derive(string salt, string name, int sizeInBytes)
    {
        var key = new byte[sizeInBytes];
        var offset = 0;
        var counter = 0;
        while (offset < sizeInBytes)
        {
            var block = SHA256.HashData(Encoding.UTF8.GetBytes($"{salt}|{name}|{counter}"));
            var take = Math.Min(block.Length, sizeInBytes - offset);
            Array.Copy(block, 0, key, offset, take);
            offset += take;
            counter++;
        }

        return key;
    }
}
