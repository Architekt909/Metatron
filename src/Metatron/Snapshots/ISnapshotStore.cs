namespace Metatron.Snapshots;

/// <summary>
/// Persists and retrieves projection <see cref="Snapshot"/>s (Metatron ADR-0007). Snapshots are keyed by
/// (<see cref="Snapshot.ProjectionName"/>, <see cref="Snapshot.ThroughSequence"/>); multiple watermarks per
/// projection may coexist. A snapshot store rides in the same substrate as the log but is not part of it — it
/// is a derived acceleration that <see cref="Projections.Replayer.RebuildFromSnapshot"/> reads and that
/// truncation relies on to keep the removed range recoverable.
/// </summary>
public interface ISnapshotStore
{
    /// <summary>Saves <paramref name="snapshot"/>, replacing any existing snapshot at the same (name, sequence).</summary>
    void Save(Snapshot snapshot);

    /// <summary>Returns the highest-watermark snapshot for <paramref name="projectionName"/>, or <see langword="null"/> if none.</summary>
    Snapshot? TryLoadLatest(string projectionName);

    /// <summary>
    /// Returns the highest-watermark snapshot for <paramref name="projectionName"/> whose
    /// <see cref="Snapshot.ThroughSequence"/> does not exceed <paramref name="throughSequence"/>, or
    /// <see langword="null"/> if none qualifies. This is the snapshot a resume-from-snapshot replay to a
    /// target sequence needs (Metatron ADR-0007): the newest one that does not overshoot the target. The bound is
    /// inclusive: a snapshot at exactly <paramref name="throughSequence"/> qualifies. A store returns it by reading
    /// only that one snapshot's blob — never materializing every snapshot to pick the best (ADR-0047) — so a
    /// cold replay over a projection with many snapshots stays O(1) in blobs deserialized rather than O(N).
    /// </summary>
    Snapshot? TryLoadLatestBefore(string projectionName, long throughSequence);

    /// <summary>Returns the snapshot at exactly (<paramref name="projectionName"/>, <paramref name="throughSequence"/>), or <see langword="null"/>.</summary>
    Snapshot? TryLoad(string projectionName, long throughSequence);

    /// <summary>Lists every snapshot for <paramref name="projectionName"/>, ascending by <see cref="Snapshot.ThroughSequence"/>.</summary>
    IReadOnlyList<Snapshot> List(string projectionName);

    /// <summary>
    /// Lists the metadata of every snapshot for <paramref name="projectionName"/>, ascending by
    /// <see cref="SnapshotInfo.ThroughSequence"/> — the same set and order as <see cref="List"/>, without the
    /// <see cref="Snapshot.State"/> blobs. Use it for retention: pick the watermarks to drop from the metadata,
    /// then <see cref="Delete"/> each, instead of materializing every blob just to read its watermark.
    /// </summary>
    /// <remarks>
    /// The default implementation delegates to <see cref="List"/> and so does load every blob; it exists only so
    /// an existing third-party <see cref="ISnapshotStore"/> keeps compiling. A store that can read metadata alone
    /// overrides it — the SQLite store never reads the blob column, and the in-memory store copies no bytes.
    /// </remarks>
    IReadOnlyList<SnapshotInfo> ListInfo(string projectionName) =>
    [
        .. List(projectionName).Select(s => new SnapshotInfo
        {
            ProjectionName = s.ProjectionName,
            ThroughSequence = s.ThroughSequence,
            CreatedAt = s.CreatedAt,
            StateVersion = s.StateVersion,
            StateLength = s.State.LongLength,
        }),
    ];

    /// <summary>Deletes the snapshot at (<paramref name="projectionName"/>, <paramref name="throughSequence"/>) if present.</summary>
    void Delete(string projectionName, long throughSequence);
}
