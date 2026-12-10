namespace Metatron.Sqlite;

// What a stored payload_codec marker means, for every marker a Metatron writer stores. Published markers are a
// compatibility contract (ADR-0007, ADR-0018, ADR-0036, ADR-0103):
// - 0: the payload is stored verbatim as TEXT. It is also migration #2's column default, so every row written before
//   compression existed reads back as verbatim TEXT.
// - 1: the compression slot. The built-in ZstdPayloadCodec stores its frames here; a consumer's own compressor may
//   take the slot instead (IPayloadCodec.CodecId).
// - 2 and 3: AES-GCM with no Additional Authenticated Data over the verbatim payload (2) or over the configured codec's
//   bytes (3). Read-only: data written before ADR-0036 keeps them.
// - 4 and 5: the stream-bound successors of 2 and 3 (ADR-0036), which every new encrypted append without a key scope
//   writes.
// - 6 to 255: a consumer's own IPayloadCodec, whose id is a byte. The store writes the codec's id as the marker.
// - 256 and 257: the key-scoped twins of 4 and 5 (ADR-0103). They sit above a byte on purpose, so no consumer's codec
//   can claim them.
// Any other value is no marker a Metatron writer stores.
internal static class PayloadCodecMarker
{
    internal const long Verbatim = 0;
    internal const byte Zstd = 1;
    internal const long EncryptedVerbatim = 2;
    internal const long EncryptedCompressed = 3;
    internal const long EncryptedVerbatimAad = 4;
    internal const long EncryptedCompressedAad = 5;
    internal const long FirstCustom = 6;
    internal const long LastCustom = byte.MaxValue;
    internal const long EncryptedVerbatimLabelled = 256;
    internal const long EncryptedCompressedLabelled = 257;

    /// <summary>What the stored <paramref name="marker"/> means (see the list above).</summary>
    internal static StoredPayloadKind Classify(long marker) => marker switch
    {
        Verbatim => StoredPayloadKind.Verbatim,
        Zstd => StoredPayloadKind.Zstd,
        >= EncryptedVerbatim and <= EncryptedCompressedAad => StoredPayloadKind.Encrypted,
        >= FirstCustom and <= LastCustom => StoredPayloadKind.Custom,
        EncryptedVerbatimLabelled or EncryptedCompressedLabelled => StoredPayloadKind.Encrypted,
        _ => StoredPayloadKind.Unknown,
    };

    /// <summary>
    /// Whether <paramref name="codecId"/> is a marker the store writes for itself (the verbatim marker and the encrypted
    /// framings a byte can name), which a consumer's codec must not claim.
    /// </summary>
    internal static bool IsReservedForStore(byte codecId) =>
        Classify(codecId) is StoredPayloadKind.Verbatim or StoredPayloadKind.Encrypted;
}

/// <summary>What a stored payload_codec marker means (<see cref="PayloadCodecMarker.Classify"/>).</summary>
internal enum StoredPayloadKind
{
    /// <summary>Marker 0: verbatim TEXT.</summary>
    Verbatim,

    /// <summary>Marker 1: the compression slot, which the built-in zstd codec uses.</summary>
    Zstd,

    /// <summary>Markers 2 to 5, 256 and 257: an AES-GCM blob under a per-stream or key-scoped data key.</summary>
    Encrypted,

    /// <summary>Markers 6 to 255: a consumer's own codec.</summary>
    Custom,

    /// <summary>Any other value: no Metatron writer stores it.</summary>
    Unknown,
}
