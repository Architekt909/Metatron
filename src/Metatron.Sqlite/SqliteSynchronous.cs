namespace Metatron.Sqlite;

/// <summary>
/// The SQLite <c>PRAGMA synchronous</c> durability level applied to every opened connection — it governs
/// whether a commit fsyncs the write-ahead log before returning. For an append-only audit log the safe
/// default is <see cref="Full"/>: an acknowledged <c>Append</c> survives an OS crash or a power loss.
/// </summary>
public enum SqliteSynchronous
{
    /// <summary>No fsync (0). Fastest, NOT crash-safe — a power loss can corrupt the database. Never for an audit log.</summary>
    Off = 0,

    /// <summary>Fsync at checkpoint only (1). In WAL mode the most recent commits since the last checkpoint can be lost on power loss.</summary>
    Normal = 1,

    /// <summary>Fsync the WAL on every commit (2). Acknowledged appends survive power loss. The Metatron default.</summary>
    Full = 2,

    /// <summary><see cref="Full"/> plus an extra directory sync (3). Marginally more durable than <see cref="Full"/>, marginally slower.</summary>
    Extra = 3,
}
