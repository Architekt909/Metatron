using System.Diagnostics.CodeAnalysis;
using Metatron.Projections;

namespace Metatron.Snapshots;

/// <summary>
/// Thrown by the replayer's snapshot-resume path (Metatron ADR-0064) when a stored snapshot's
/// <see cref="Snapshot.StateVersion"/> does not match the projection's current
/// <see cref="ISnapshotable.StateVersion"/>: the blob predates a change to the projection's state shape or fold
/// logic, so restoring it would seed wrong-but-plausible state. Refused loudly rather than silently misread —
/// the same fail-closed philosophy as ADR-0048's truncated-prefix guard. The recovery is a full
/// <see cref="Replayer.Rebuild"/> from events; if the prefix was also truncated, that rebuild in turn throws
/// <see cref="TruncatedHistoryException"/> — the inherent mismatch-after-truncation dead-end, which never
/// guesses. A dedicated type so a consumer can catch precisely (re-snapshot, or rebuild) instead of swallowing
/// the broader <see cref="InvalidOperationException"/>. Derives from <see cref="InvalidOperationException"/>,
/// like <see cref="TruncatedHistoryException"/>.
/// </summary>
[SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
    Justification = "Deliberate: this exception must always carry (projection, stored version, current version): "
        + "a bare instance would defeat the precise catch / re-snapshot mapping it exists to enable (mirrors TruncatedHistoryException).")]
public sealed class SnapshotStateVersionMismatchException : InvalidOperationException
{
    /// <summary>Creates the mismatch failure for <paramref name="projectionName"/>.</summary>
    public SnapshotStateVersionMismatchException(string projectionName, int storedStateVersion, int currentStateVersion)
        : base($"Snapshot for projection '{projectionName}' was captured at state version {storedStateVersion}, but the "
            + $"projection now reports state version {currentStateVersion}: the snapshot format is stale. Rebuild "
            + $"'{projectionName}' from events (and re-snapshot); a matching snapshot is required to resume from one.")
    {
        ProjectionName = projectionName;
        StoredStateVersion = storedStateVersion;
        CurrentStateVersion = currentStateVersion;
    }

    /// <summary>The projection whose snapshot was refused.</summary>
    public string ProjectionName { get; }

    /// <summary>The <see cref="Snapshot.StateVersion"/> the refused snapshot was captured with.</summary>
    public int StoredStateVersion { get; }

    /// <summary>The projection's current <see cref="ISnapshotable.StateVersion"/>.</summary>
    public int CurrentStateVersion { get; }
}
