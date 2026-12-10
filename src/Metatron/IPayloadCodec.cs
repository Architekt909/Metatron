namespace Metatron;

/// <summary>
/// Transforms an opaque payload's bytes for at-rest storage — typically compression — behind a stable,
/// per-row <see cref="CodecId"/> marker so a store can mix codecs and always know how to read a row back
/// (Metatron ADR-0007). The transform is pure (no I/O); concrete codecs live in adapters, never the core,
/// exactly like <see cref="IKeyProvider"/>. Metatron never inspects the bytes — it only encodes/decodes them.
/// </summary>
public interface IPayloadCodec
{
    /// <summary>
    /// The stable identifier persisted alongside each encoded row so it can be decoded later; once published, a
    /// value is a forever compatibility contract (the same discipline as a stable <c>kind</c>) so old rows stay
    /// readable when codecs change. Reserved ids a custom codec must not use: <c>0</c> ("stored verbatim", no
    /// codec) and <c>2</c>–<c>5</c> (the store's encrypted-payload framings). <c>1</c> is the compression slot:
    /// the built-in <c>ZstdPayloadCodec</c> uses it, and a custom compressor may take it instead. Any other custom
    /// codec uses a value <c>&gt;= 6</c>. The SQLite store rejects a codec on a reserved marker at construction
    /// rather than write an unreadable row.
    /// </summary>
    byte CodecId { get; }

    /// <summary>Encodes <paramref name="plaintext"/> for storage (e.g. compresses it).</summary>
    byte[] Encode(ReadOnlySpan<byte> plaintext);

    /// <summary>Restores the original bytes from <paramref name="encoded"/> — the exact inverse of <see cref="Encode"/>.</summary>
    byte[] Decode(ReadOnlySpan<byte> encoded);
}
