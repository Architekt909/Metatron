namespace Metatron.Tests.Fakes;

/// <summary>
/// Pure byte-mutation helpers for the negative/fuzz battery: they model an attacker or a
/// corrupt disk tampering with stored bytes (AES-GCM blobs, zstd frames, chain hashes, NDJSON lines). Every
/// helper returns a NEW array so the original stays intact for before/after assertions.
/// </summary>
internal static class Corrupt
{
    /// <summary>Return a copy with the byte at <paramref name="index"/> inverted (XOR 0xFF) — a guaranteed change.</summary>
    internal static byte[] FlipByteAt(byte[] data, int index)
    {
        var copy = (byte[])data.Clone();
        copy[index] ^= 0xFF;
        return copy;
    }

    /// <summary>Flip the single bit at <paramref name="bitIndex"/> — the minimal possible corruption.</summary>
    internal static byte[] FlipBitAt(byte[] data, int bitIndex)
    {
        var copy = (byte[])data.Clone();
        copy[bitIndex / 8] ^= (byte)(1 << (bitIndex % 8));
        return copy;
    }

    /// <summary>Flip the last byte — for AES-GCM blobs this hits the tag, the cheapest way to fail auth.</summary>
    internal static byte[] FlipLastByte(byte[] data) => FlipByteAt(data, data.Length - 1);

    /// <summary>Return the first <paramref name="length"/> bytes — models a truncated/partial write.</summary>
    internal static byte[] TruncateTo(byte[] data, int length) => data[..length];

    /// <summary>Concatenate two byte runs — models splicing fragments of two blobs together.</summary>
    internal static byte[] Concat(byte[] head, byte[] tail) => [.. head, .. tail];
}

/// <summary>
/// File-level corruption of a closed SQLite database — disk rot / partial writes / a non-database file.
/// The store must reject these LOUDLY (a typed SqliteException), never return wrong-but-plausible data.
/// Call only after the owning store is disposed (Pooling=false releases the file).
/// </summary>
internal static class FileCorrupt
{
    /// <summary>Overwrite the 16-byte "SQLite format 3\0" magic header so the file is no longer a database.</summary>
    internal static void SmashHeader(string dbFile)
    {
        using var fs = new FileStream(dbFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Span<byte> garbage = stackalloc byte[16];
        garbage.Fill(0xFF);
        fs.Write(garbage);
    }

    /// <summary>Cut the file off at <paramref name="keepBytes"/> — a torn/partial write.</summary>
    internal static void TruncateTo(string dbFile, long keepBytes)
    {
        using var fs = new FileStream(dbFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        fs.SetLength(keepBytes);
    }
}
