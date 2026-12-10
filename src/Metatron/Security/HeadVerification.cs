namespace Metatron.Security;

/// <summary>
/// The result of the O(1) head-anchor integrity check (Metatron ADR-0025): whether the committed head
/// anchor still names the actual head of the log, plus the head's position and chain hash for use as an
/// incremental-verification watermark. The cheap per-tick companion to a full chain walk
/// (<see cref="IntegrityReport"/>) — it sees a truncated, rewritten, or regressed tail without reading the
/// whole log, but is deliberately blind to a content rewrite of an interior row (that is the forward walk's
/// job). Read-only to produce.
/// </summary>
public sealed record HeadVerification
{
    /// <summary>
    /// True when the committed anchor matches the actual head, or the log is empty. False is fail-closed:
    /// the tail is truncated/rewritten, the anchor regressed, or a non-empty log lost its anchor. Computed from
    /// <see cref="Status"/>, so the two can never disagree.
    /// </summary>
    public bool IsIntact => Status is HeadIntegrityStatus.Intact or HeadIntegrityStatus.Empty;

    /// <summary>The precise head-integrity state — see <see cref="HeadIntegrityStatus"/>.</summary>
    public required HeadIntegrityStatus Status { get; init; }

    /// <summary>
    /// The actual head sequence (0 for an empty log). With <see cref="HeadChainHash"/> this is the
    /// last-known-good watermark to record after a clean verify and pass to an incremental
    /// <c>VerifyIntegrity(HeadSequence + 1)</c> next time.
    /// </summary>
    public required long HeadSequence { get; init; }

    /// <summary>
    /// The head row's stored chain hash (32 bytes) — the watermark currency for cheap head-change
    /// detection. Null for an empty log. Each verification carries its own array; changing it does not affect the store.
    /// </summary>
    public byte[]? HeadChainHash { get; init; }

    /// <summary>A human-readable description of the fault, when <see cref="IsIntact"/> is false; null otherwise.</summary>
    public string? Failure { get; init; }
}

/// <summary>
/// The precise outcome surfaced by <see cref="HeadVerification.Status"/>. A caller can collapse it to the
/// <see cref="HeadVerification.IsIntact"/> boolean, or map the individual fault states to its own UI
/// (e.g. a sticky "broken" vs an "unknown, never green" for <see cref="NoAnchor"/>).
/// </summary>
public enum HeadIntegrityStatus
{
    /// <summary>The anchor matches the actual head — the tail is intact.</summary>
    Intact,

    /// <summary>The log is empty (no head to protect) — vacuously intact.</summary>
    Empty,

    /// <summary>The actual head is below the recorded anchor — the newest rows were dropped (tail truncation).</summary>
    TailTruncated,

    /// <summary>The anchor's sequence or MAC disagrees with the actual head.</summary>
    AnchorMismatch,

    /// <summary>A non-empty log carries no anchor row, so a cut tail cannot be ruled out; never treat as green.</summary>
    NoAnchor,
}
