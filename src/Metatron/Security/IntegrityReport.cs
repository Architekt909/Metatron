namespace Metatron.Security;

/// <summary>
/// The result of walking the tamper-evident chain (Metatron ADR-0017): either the whole verified range
/// recomputed cleanly, or the first divergence is named. On an unkeyed log, rows written before the chain
/// existed (a contiguous null-hash prefix from before the migration) are counted in
/// <see cref="PreChainCount"/>, not failed. On a keyed log every row carries a chain hash, so the walk
/// fails at the first row without one.
/// </summary>
public sealed record IntegrityReport
{
    /// <summary>True when every chained row in the range recomputed to its stored hash.</summary>
    public required bool IsValid { get; init; }

    /// <summary>How many rows the walk examined (pre-chain rows included).</summary>
    public required long CheckedCount { get; init; }

    /// <summary>How many examined rows predate the chain (legal only as a contiguous prefix, and only on an unkeyed log: on
    /// a keyed log a row without a chain hash is a divergence).</summary>
    public required long PreChainCount { get; init; }

    /// <summary>The first sequence whose stored hash does not match the recomputation, when invalid.</summary>
    public long? FirstDivergenceSequence { get; init; }

    /// <summary>A human-readable description of the failure, when invalid.</summary>
    public string? Failure { get; init; }
}
