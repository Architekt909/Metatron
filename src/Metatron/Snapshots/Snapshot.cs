namespace Metatron.Snapshots;

/// <summary>
/// A point-in-time capture of a projection's state, so replay can resume from here instead of folding from
/// sequence 0 (Metatron ADR-0007). <see cref="State"/> is an opaque blob produced by the projection's
/// <see cref="ISnapshotable.CaptureState"/> — Metatron stores and returns it verbatim, never inspecting it
/// (the same opaque discipline as <see cref="EventEnvelope.Payload"/>). A snapshot is a derived, replaceable
/// acceleration, never the source of truth.
/// </summary>
public sealed record Snapshot
{
    /// <summary>The <see cref="Projections.IProjection.Name"/> this snapshot belongs to.</summary>
    public required string ProjectionName { get; init; }

    /// <summary>The highest event <see cref="EventEnvelope.Sequence"/> folded into <see cref="State"/>.</summary>
    public required long ThroughSequence { get; init; }

    /// <summary>The projection's opaque captured state. Metatron never inspects it.</summary>
    public required byte[] State { get; init; }

    /// <summary>When the snapshot was taken, as the consumer that builds it records it (typically from its <see cref="IClock"/>).</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>
    /// The consumer-declared schema/logic version of <see cref="State"/> (Metatron ADR-0064), set by the consumer when it builds the snapshot
    /// from <see cref="ISnapshotable.StateVersion"/>. Metatron stores it beside the opaque blob and, on restore,
    /// refuses a snapshot whose version does not match the projection's current
    /// <see cref="ISnapshotable.StateVersion"/> — forcing a full rebuild rather than feeding a stale-format blob
    /// into changed code. Optional: <c>0</c> is the legacy/unversioned default — a snapshot taken before
    /// versioning, or by a consumer that never overrides the version, carries 0 and restores unchanged as long as
    /// the projection also reports 0. Not <c>required</c>, so existing construction sites compile unchanged.
    /// </summary>
    public int StateVersion { get; init; }
}
