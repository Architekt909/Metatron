using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace Metatron.Testing;

/// <summary>
/// An in-memory <see cref="IKeyProvider"/> for tests/dev. Keys are <b>deterministically derived</b> from the
/// name (SHA-256 chain) so runs are reproducible, and cached so the same name always returns the same key.
/// NOT for production secrets — there is no OS protection here.
/// </summary>
public sealed class InMemoryKeyProvider : IKeyLookup
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);

    /// <inheritdoc/>
    /// <exception cref="CryptographicException">A key named <paramref name="name"/> already exists with a different size,
    /// which every real provider refuses too.</exception>
    public byte[] GetOrCreateKey(string name, int sizeInBytes = 32)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sizeInBytes);

        lock (_gate)
        {
            if (!_keys.TryGetValue(name, out var key))
            {
                key = Derive(name, sizeInBytes);
                _keys[name] = key;
            }
            else if (key.Length != sizeInBytes)
            {
                // Every real provider refuses a stored key of another size rather than hand it back, so a double that
                // returned it would let a consumer test pass that fails against DPAPI, the Keychain or libsecret.
                throw new CryptographicException(
                    $"The key '{name}' is {key.Length} bytes but {sizeInBytes} were requested; a key keeps the size it was created with.");
            }

            return key;
        }
    }

    /// <inheritdoc/>
    public bool CanLookUp => true;

    /// <inheritdoc/>
    /// <remarks>Answers from the entries that were actually created, and never derives one: a name is present only
    /// after a <see cref="GetOrCreateKey"/> for it, even though its bytes could be computed from the name. A key of
    /// another size is refused, as on <see cref="GetOrCreateKey"/>.</remarks>
    /// <exception cref="CryptographicException">The key exists with a different size.</exception>
    public bool TryGetKey(string name, int sizeInBytes, [NotNullWhen(true)] out byte[]? key)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sizeInBytes);

        lock (_gate)
        {
            if (!_keys.TryGetValue(name, out var stored))
            {
                key = null;
                return false;
            }

            if (stored.Length != sizeInBytes)
            {
                throw new CryptographicException(
                    $"The key '{name}' is {stored.Length} bytes but {sizeInBytes} were requested; a key keeps the size it was created with.");
            }

            key = stored;
            return true;
        }
    }

    private static byte[] Derive(string name, int size)
    {
        var result = new byte[size];
        var block = SHA256.HashData(Encoding.UTF8.GetBytes(name));
        var offset = 0;
        while (offset < size)
        {
            var take = Math.Min(block.Length, size - offset);
            Array.Copy(block, 0, result, offset, take);
            offset += take;
            block = SHA256.HashData(block);
        }

        return result;
    }
}
