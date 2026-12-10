using Metatron.Snapshots;

namespace Metatron.Testing;

/// <summary>
/// A dictionary-backed in-memory <see cref="ISnapshotStore"/> (Metatron ADR-0007). Thread-safe and
/// deterministic, mirroring <c>SqliteSnapshotStore</c> semantics so a consumer can exercise snapshot + replay
/// from the ports alone, and so SQLite-vs-memory parity tests can compare the two.
/// </summary>
public sealed class InMemorySnapshotStore : ISnapshotStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Name, long Sequence), Snapshot> _snapshots = [];

    /// <inheritdoc/>
    public void Save(Snapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_gate)
            _snapshots[(snapshot.ProjectionName, snapshot.ThroughSequence)] = snapshot;
    }

    /// <inheritdoc/>
    public Snapshot? TryLoadLatest(string projectionName)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);
        lock (_gate)
        {
            Snapshot? best = null;
            foreach (var snapshot in _snapshots.Values)
            {
                if (string.Equals(snapshot.ProjectionName, projectionName, StringComparison.Ordinal)
                    && (best is null || snapshot.ThroughSequence > best.ThroughSequence))
                {
                    best = snapshot;
                }
            }

            return best;
        }
    }

    /// <inheritdoc/>
    public Snapshot? TryLoadLatestBefore(string projectionName, long throughSequence)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);
        lock (_gate)
        {
            // The newest snapshot for this projection that does not overshoot the target watermark — mirroring
            // SqliteSnapshotStore.TryLoadLatestBefore so the in-memory double cannot drift from the real store
            // (ADR-0047). A dictionary scan is already O(N) here; the parity that matters is the semantics
            // (highest through_sequence <= target), which the SQLite store serves index-only.
            Snapshot? best = null;
            foreach (var snapshot in _snapshots.Values)
            {
                if (string.Equals(snapshot.ProjectionName, projectionName, StringComparison.Ordinal)
                    && snapshot.ThroughSequence <= throughSequence
                    && (best is null || snapshot.ThroughSequence > best.ThroughSequence))
                {
                    best = snapshot;
                }
            }

            return best;
        }
    }

    /// <inheritdoc/>
    public Snapshot? TryLoad(string projectionName, long throughSequence)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);
        lock (_gate)
            return _snapshots.TryGetValue((projectionName, throughSequence), out var snapshot) ? snapshot : null;
    }

    /// <inheritdoc/>
    public IReadOnlyList<Snapshot> List(string projectionName)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);
        lock (_gate)
            return
            [
                .. _snapshots.Values
                    .Where(s => string.Equals(s.ProjectionName, projectionName, StringComparison.Ordinal))
                    .OrderBy(s => s.ThroughSequence),
            ];
    }

    /// <inheritdoc/>
    public IReadOnlyList<SnapshotInfo> ListInfo(string projectionName)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);
        lock (_gate)
            return
            [
                .. _snapshots.Values
                    .Where(s => string.Equals(s.ProjectionName, projectionName, StringComparison.Ordinal))
                    .OrderBy(s => s.ThroughSequence)
                    .Select(s => new SnapshotInfo
                    {
                        ProjectionName = s.ProjectionName,
                        ThroughSequence = s.ThroughSequence,
                        CreatedAt = s.CreatedAt,
                        StateVersion = s.StateVersion,
                        StateLength = s.State.LongLength,
                    }),
            ];
    }

    /// <inheritdoc/>
    public void Delete(string projectionName, long throughSequence)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);
        lock (_gate)
            _snapshots.Remove((projectionName, throughSequence));
    }
}
