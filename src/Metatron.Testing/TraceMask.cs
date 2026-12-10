namespace Metatron.Testing;

/// <summary>
/// Declared volatility masking for trace comparison (Metatron ADR-0019, codifying the ADR-0002 rule):
/// nondeterministic content — an LLM's output payload, wall-clock stamps from a live capture, runtime
/// ids — is captured in the trace but deliberately excluded from assertion. Masking is explicit and
/// per-field, so a consumer never weakens whole assertions ad hoc to get past one volatile field.
/// </summary>
public sealed record TraceMask
{
    /// <summary>Masks nothing — full byte-for-byte assertion (the default for deterministic traces).</summary>
    public static TraceMask None { get; } = new();

    /// <summary>Exclude <see cref="EventEnvelope.Id"/> values (live-captured ids vary per run).</summary>
    public bool MaskIds { get; init; }

    /// <summary>Exclude <see cref="EventEnvelope.OccurredAt"/> values (live-captured clocks vary per run).</summary>
    public bool MaskOccurredAt { get; init; }

    /// <summary>
    /// Kinds whose <see cref="EventEnvelope.Payload"/> is excluded from assertion — the LLM-output rule:
    /// the payload is real in the trace, but its content is legitimately nondeterministic.
    /// </summary>
    public IReadOnlyCollection<string> MaskedPayloadKinds { get; init; } = [];

    // The neutral stand-ins; constants so masked comparisons stay deterministic themselves.
    private const string MaskedText = "(masked)";
    private static readonly DateTimeOffset MaskedInstant = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Returns <paramref name="event"/> with every masked field replaced by a neutral constant.</summary>
    public EventEnvelope Apply(EventEnvelope @event)
    {
        ArgumentNullException.ThrowIfNull(@event);
        var masked = @event;
        if (MaskIds)
            masked = masked with { Id = MaskedText };
        if (MaskOccurredAt)
            masked = masked with { OccurredAt = MaskedInstant };
        if (MaskedPayloadKinds.Contains(@event.Kind, StringComparer.Ordinal))
            masked = masked with { Payload = MaskedText };
        return masked;
    }
}
