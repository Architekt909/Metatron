using System.Security.Cryptography;
using System.Text;

namespace Metatron.Tests.Fakes;

/// <summary>
/// A non-revocable <see cref="IKeyProvider"/> that records the exact name and size it last received and
/// returns a deterministic key derived from the (already-scoped) name. Used to prove a
/// <c>ScopedKeyProvider</c> forwards the SCOPED name (never the raw one) and hands the inner array back
/// as-is. Deterministic per name, so two instances agree on the same name — the cross-implementation
/// contract check ("scoped over inner == inner over a pre-scoped name") holds.
/// </summary>
internal sealed class RecordingKeyProvider : IKeyProvider
{
    public string? LastName { get; private set; }
    public int LastSize { get; private set; }
    public byte[]? LastReturned { get; private set; }

    public byte[] GetOrCreateKey(string name, int sizeInBytes = 32)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        LastName = name;
        LastSize = sizeInBytes;
        LastReturned = DeterministicKey(name, sizeInBytes);
        return LastReturned;
    }

    // A pure name -> key function (SHA-256 of the name, stretched/truncated to size). Determinism per name
    // is the IKeyProvider contract; making it pure here lets two instances return equal bytes for one name.
    internal static byte[] DeterministicKey(string name, int size)
    {
        var key = new byte[size];
        var seed = Encoding.UTF8.GetBytes(name);
        for (var offset = 0; offset < size; offset += 32)
        {
            var block = SHA256.HashData([.. seed, .. BitConverter.GetBytes(offset)]);
            Array.Copy(block, 0, key, offset, Math.Min(32, size - offset));
        }

        return key;
    }
}

/// <summary>
/// A revocable <see cref="IRevocableKeyProvider"/> twin of <see cref="RecordingKeyProvider"/> that also
/// records the last revoked name and lets a test fix <see cref="CanRevoke"/> and force <see cref="RevokeKey"/>
/// to throw a sentinel — so the decorator's capability reflection, scoped-name forwarding, and
/// unwrapped-exception propagation can all be asserted precisely.
/// </summary>
internal sealed class RecordingRevocableKeyProvider(bool canRevoke = true, Exception? revokeThrows = null)
    : IRevocableKeyProvider
{
    public string? LastName { get; private set; }
    public int LastSize { get; private set; }
    public byte[]? LastReturned { get; private set; }
    public string? LastRevokedName { get; private set; }

    public bool CanRevoke => canRevoke;

    public byte[] GetOrCreateKey(string name, int sizeInBytes = 32)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        LastName = name;
        LastSize = sizeInBytes;
        LastReturned = RecordingKeyProvider.DeterministicKey(name, sizeInBytes);
        return LastReturned;
    }

    public void RevokeKey(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        LastRevokedName = name;
        if (revokeThrows is not null)
            throw revokeThrows;
    }
}
