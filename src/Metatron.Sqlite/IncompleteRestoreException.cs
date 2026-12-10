using System.Diagnostics.CodeAnalysis;

namespace Metatron.Sqlite;

/// <summary>
/// Thrown by <see cref="SqliteEventStore.RestoreFromArchiveAsync"/> when the chosen generation's base is empty, or its
/// restored copy falls short of the generation's manifest (Metatron ADR-0053): a highest assigned sequence below its
/// <see cref="ReplicationManifest.HeadSequence"/>, frames shorter than its <see cref="ReplicationManifest.CommittedWalBytes"/>,
/// or a frame SQLite could not apply before the frames' last commit; or when a manifest records a head that no generation
/// with a base reaches. The replica is incomplete or stale, typically a base restored without all its WAL frames, so the restore fails closed rather than
/// silently coming up at an older, internally consistent state.
/// </summary>
[SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
    Justification = "Restore raises this with a single actionable message it composes itself; the message-only "
        + "shape is the only one used and it is never serialized or wrapped (mirrors TruncatedHistoryException).")]
public sealed class IncompleteRestoreException : InvalidOperationException
{
    /// <summary>Creates the exception with an actionable, fail-closed message.</summary>
    public IncompleteRestoreException(string message)
        : base(message)
    {
    }
}
