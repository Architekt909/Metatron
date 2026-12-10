namespace Metatron;

/// <summary>
/// The persisted, append-only unit of the log. <see cref="Kind"/> and <see cref="Payload"/> are opaque to
/// Metatron — the consumer owns their meaning (Metatron ADR-0001); everything else is foundation
/// bookkeeping. <see cref="Sequence"/> is assigned by the store on append and is globally monotonic.
/// </summary>
public sealed record EventEnvelope
{
    /// <summary>Opaque unique id, assigned from <see cref="IIdGenerator"/> at append time.</summary>
    public required string Id { get; init; }

    /// <summary>Globally monotonic position in the log, assigned by the store on append (1-based).</summary>
    public required long Sequence { get; init; }

    /// <summary>
    /// The instant the event was <b>appended</b> (record time), taken from <see cref="IClock"/> — NOT a domain
    /// occurrence time despite the name. Put any domain "when did it happen" timestamp in the <see cref="Payload"/>.
    /// </summary>
    public required DateTimeOffset OccurredAt { get; init; }

    /// <summary>Logical stream (aggregate / partition) the event belongs to. Opaque to Metatron.</summary>
    public required string StreamId { get; init; }

    /// <summary>Stable kind discriminator — a compatibility contract (ADR-0002). Opaque to Metatron.</summary>
    public required string Kind { get; init; }

    /// <summary>Opaque JSON payload. Metatron never inspects it.</summary>
    public required string Payload { get; init; }

    /// <summary>Consumer-owned schema version of <see cref="Payload"/>, for forward migration.</summary>
    public required int SchemaVersion { get; init; }

    // The three fields below are nullable and NOT required (ADR-0011): rows written before the fields
    // existed read back as null, committed NDJSON goldens stay valid (absent ⇒ null), and construction
    // sites compile unchanged. Declared after SchemaVersion so serialized property order extends the
    // established line format instead of reshuffling it.

    /// <summary>
    /// Opaque correlation id: which originating request/run/session this event belongs to (ADR-0011).
    /// Consumer-supplied via <see cref="EventData"/>; null when the consumer didn't stamp one.
    /// </summary>
    public string? CorrelationId { get; init; }

    /// <summary>
    /// Opaque causation id: which prior event directly triggered this one (ADR-0011). Consumer-supplied
    /// via <see cref="EventData"/>; null when the consumer didn't stamp one.
    /// </summary>
    public string? CausationId { get; init; }

    /// <summary>
    /// Optional opaque JSON for consumer-owned envelope-level annotations (ADR-0011). Same opacity
    /// contract as <see cref="Payload"/>: stored and returned verbatim, never inspected.
    /// </summary>
    public string? Metadata { get; init; }
}
