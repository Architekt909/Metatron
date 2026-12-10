using System.Security.Cryptography;

namespace Metatron.Sqlite;

/// <summary>
/// AES-256-GCM framing for crypto-shredding (Metatron ADR-0018), used both to encrypt payloads under a
/// per-scope data key and to wrap data keys under the master key. One blob layout for both uses:
/// <c>nonce (12 bytes, CSPRNG) || ciphertext (plaintext length) || tag (16 bytes)</c> — the nonce is
/// random per encryption (never reused under a key), and the GCM tag authenticates the whole blob, so
/// any bit-flip fails decryption loudly (CryptographicException), never as garbage plaintext.
/// </summary>
/// <remarks>
/// <para><b>Additional Authenticated Data (AAD, ADR-0036).</b> The optional
/// <c>associatedData</c> is mixed into the GCM tag computation but is not stored in the blob — the blob
/// layout above is unchanged, so on-disk size is identical. Decryption must supply the same bytes or the
/// tag fails (<see cref="AuthenticationTagMismatchException"/>). Payload encryption binds the AAD to the
/// row's <c>stream_id</c>, so a ciphertext blob encrypted for stream A fails authentication if transplanted
/// to a row in stream B — a valid blob cannot be moved between streams and decrypt to valid-but-wrong
/// plaintext. Key-wrapping binds the key's scope as AAD too (ADR-0069), so a wrapped key cannot be moved to another
/// scope's row either; only legacy rows (wrap codec 1) still unwrap with empty AAD, and they are never written anew.</para>
/// </remarks>
internal static class PayloadCrypto
{
    // The AES-256 key length every key this type encrypts under must have: a per-scope data key, the payload
    // master that wraps it, and a per-scope key-encryption key. Not the chain key's length (ChainHash.Length),
    // which is an HMAC key and only happens to be the same size.
    internal const int KeyLength = 32;

    private const int NonceLength = 12; // AES-GCM standard nonce size
    private const int TagLength = 16;   // full-strength GCM tag

    // Empty associated data — the wrap/legacy default (no position binding). Named for readability at call sites.
    internal static ReadOnlySpan<byte> NoAssociatedData => default;

    internal static byte[] Encrypt(byte[] key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        var blob = new byte[NonceLength + plaintext.Length + TagLength];
        var nonce = blob.AsSpan(0, NonceLength);
        var ciphertext = blob.AsSpan(NonceLength, plaintext.Length);
        var tag = blob.AsSpan(NonceLength + plaintext.Length, TagLength);

        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagLength);
        // associatedData authenticates (binds) the blob to its context without being stored; an empty span
        // is the no-binding case (AesGcm accepts a default/empty associatedData).
        aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
        return blob;
    }

    internal static byte[] Decrypt(byte[] key, ReadOnlySpan<byte> blob, ReadOnlySpan<byte> associatedData)
    {
        if (blob.Length < NonceLength + TagLength)
            throw new CryptographicException("Encrypted payload blob is too short to carry nonce + tag; refusing to decode.");

        var nonce = blob[..NonceLength];
        var ciphertext = blob[NonceLength..^TagLength];
        var tag = blob[^TagLength..];

        var plaintext = new byte[ciphertext.Length];
        using var aes = new AesGcm(key, TagLength);
        // Throws CryptographicException (AuthenticationTagMismatchException) on any tampering OR if the
        // associatedData differs from what was bound at encrypt time (e.g. a blob from another stream).
        aes.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
        return plaintext;
    }
}
