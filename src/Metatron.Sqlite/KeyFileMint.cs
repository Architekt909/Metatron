namespace Metatron.Sqlite;

/// <summary>
/// Reads a key file, or creates it and converges on whichever creator won (Metatron ADR-0079). The caller supplies what
/// is stored for a new key (<see cref="MintedKey"/>) and how stored bytes become a validated key.
/// </summary>
internal static class KeyFileMint
{
    /// <summary>How many attempts <see cref="GetOrCreate"/> makes when the key file is gone each time it is read.</summary>
    internal const int MaxAttempts = 2;

    /// <summary>A freshly minted key: <see cref="Stored"/> is written to the key file, <see cref="Key"/> is handed back.</summary>
    internal readonly record struct MintedKey(byte[] Stored, byte[] Key);

    /// <summary>
    /// Returns the key in the file at <paramref name="path"/>, creating it from <paramref name="mint"/> when it does not
    /// exist. A key this call creates is handed back only after <see cref="DurableFileSystem.CreateNoClobber(string, ReadOnlySpan{byte})"/>
    /// made its entry durable; when another creator published first, this call reads that file instead. An existing file
    /// is read without a directory sync. A file that is gone when it is read starts the attempt over, up to
    /// <see cref="MaxAttempts"/>; past that, <see cref="IOException"/>.
    /// </summary>
    internal static byte[] GetOrCreate(string path, Func<MintedKey> mint, Func<byte[], byte[]> decode)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            try
            {
                if (File.Exists(path))
                    return decode(KeyMaterial.ReadKeyFile(path));

                var minted = mint();
                return DurableFileSystem.CreateNoClobber(path, minted.Stored) == PublishOutcome.Created
                    ? minted.Key
                    : decode(KeyMaterial.ReadKeyFile(path));
            }
            catch (FileNotFoundException)
            {
                // Removed between the existence check or the publish and the read: start over, which mints again or reads
                // a newer file.
            }
        }

        throw new IOException(
            $"The key file '{path}' was removed {MaxAttempts} times while this call created or read it, so no key was handed "
            + "back. Retry.");
    }
}
