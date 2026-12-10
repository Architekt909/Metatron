namespace Metatron.Snapshots;

/// <summary>
/// The metadata of one stored <see cref="Snapshot"/>, without its <see cref="Snapshot.State"/> blob — what
/// <see cref="ISnapshotStore.ListInfo"/> returns so a consumer can make retention decisions (which watermarks to
/// keep, how much space they take) without loading every blob into memory. Every field mirrors the same-named
/// field of the <see cref="Snapshot"/> it describes, plus <see cref="StateLength"/>.
/// </summary>
public sealed record SnapshotInfo
{
    /// <summary>The <see cref="Projections.IProjection.Name"/> the snapshot belongs to.</summary>
    public required string ProjectionName { get; init; }

    /// <summary>The snapshot's watermark: the highest event sequence folded into its state.</summary>
    public required long ThroughSequence { get; init; }

    /// <summary>When the snapshot was taken, as stored with it.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>The consumer-declared state version stored with the snapshot (Metatron ADR-0064); <c>0</c> = unversioned.</summary>
    public int StateVersion { get; init; }

    /// <summary>The length of the snapshot's opaque <see cref="Snapshot.State"/> blob, in bytes.</summary>
    public required long StateLength { get; init; }
}
