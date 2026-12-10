using System.Security.Cryptography;

namespace Metatron.Security;

/// <summary>
/// Deterministic HMAC-SHA256 helper for the foundation's key handling (Metatron ADR-0001) — e.g. deriving
/// stable, unforgeable tags from a secret key. Pure and deterministic (no time, IO, or randomness), so it
/// is safe in the core and under the replay oracle.
/// </summary>
public static class Hmac
{
    /// <summary>Returns the 32-byte HMAC-SHA256 of <paramref name="data"/> under <paramref name="key"/> (a key of any length).</summary>
    public static byte[] Compute(byte[] key, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(data);
        return HMACSHA256.HashData(key, data);
    }

    /// <summary>Computes <see cref="Compute"/> and renders it as lowercase hex.</summary>
    public static string ComputeHex(byte[] key, byte[] data) => Convert.ToHexStringLower(Compute(key, data));
}
