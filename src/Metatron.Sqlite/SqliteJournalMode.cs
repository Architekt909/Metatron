namespace Metatron.Sqlite;

/// <summary>
/// The SQLite <c>PRAGMA journal_mode</c> applied to every opened connection — it governs how a transaction is
/// made atomic and crash-safe. The default is <see cref="Wal"/> (write-ahead logging): readers never block the
/// single writer and an acknowledged commit is durable without rewriting the whole file. Change it only for a
/// substrate where WAL is unsafe or unavailable — most importantly a **network filesystem** (SMB/CIFS/NFS),
/// where SQLite's WAL relies on shared-memory the network layer doesn't provide; there, the recommended profile
/// is a single long-lived writer with <see cref="SqliteLockingMode.Exclusive"/> locking and the
/// <see cref="Truncate"/> journal.
/// </summary>
public enum SqliteJournalMode
{
    /// <summary>
    /// Write-ahead logging (the Metatron default). Concurrent readers + one writer, per-commit durability at
    /// <see cref="SqliteSynchronous.Full"/>. Relies on a <c>-wal</c>/<c>-shm</c> sidecar and shared memory, so it
    /// is unsafe on a network filesystem — see the network-share guidance above.
    /// </summary>
    Wal = 0,

    /// <summary>
    /// Classic rollback journal: a <c>-journal</c> sidecar is created per transaction and deleted on commit.
    /// Works on a network filesystem. No concurrent-reader/writer benefit; a single writer is assumed.
    /// </summary>
    Delete = 1,

    /// <summary>
    /// Like <see cref="Delete"/> but the rollback journal is truncated to zero length on commit instead of
    /// deleted — usually faster than <see cref="Delete"/> and the recommended rollback mode on a network share.
    /// </summary>
    Truncate = 2,

    /// <summary>
    /// The rollback journal is held in RAM. Faster, but a crash mid-transaction can corrupt the database — NOT
    /// crash-safe. Use only for a rebuildable store, never a system of record.
    /// </summary>
    Memory = 3,
}
