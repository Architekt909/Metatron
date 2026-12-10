namespace Metatron.Security;

/// <summary>
/// The canonical per-event input to the tamper-evident chain (Metatron ADR-0017): exactly the fields a
/// stored event row carries, with the payload as its <b>stored</b> bytes (post-codec — compressed and/or
/// encrypted), not the logical string. Hashing stored bytes is what keeps the chain verifiable even
/// after ADR-0018 crypto-shredding destroys a payload's plaintext forever: the ciphertext row is still
/// there and still hashes. Built by the writer at append time and by verifiers from raw rows.
/// </summary>
public sealed record ChainFrame
{
    /// <summary>The event's opaque unique id.</summary>
    public required string Id { get; init; }

    /// <summary>The global monotonic sequence.</summary>
    public required long Sequence { get; init; }

    /// <summary>The occurred-at instant exactly as stored (round-trip text) — never re-formatted.</summary>
    public required string OccurredAtText { get; init; }

    /// <summary>The opaque stream id.</summary>
    public required string StreamId { get; init; }

    /// <summary>The stable kind discriminator.</summary>
    public required string Kind { get; init; }

    /// <summary>The per-row codec marker (0 = payload stored verbatim as TEXT).</summary>
    public required long PayloadCodec { get; init; }

    /// <summary>The payload as stored: UTF-8 bytes of the <c>TEXT</c> for codec 0, the raw <c>BLOB</c> otherwise.</summary>
    public required byte[] StoredPayload { get; init; }

    /// <summary>The consumer-owned schema version.</summary>
    public required int SchemaVersion { get; init; }

    /// <summary>Opaque correlation id; null and empty are distinct framed values (ADR-0011).</summary>
    public string? CorrelationId { get; init; }

    /// <summary>Opaque causation id; null and empty are distinct framed values (ADR-0011).</summary>
    public string? CausationId { get; init; }

    /// <summary>Opaque envelope metadata JSON; null and empty are distinct framed values (ADR-0011).</summary>
    public string? Metadata { get; init; }
}
