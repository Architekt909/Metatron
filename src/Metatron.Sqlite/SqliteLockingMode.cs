namespace Metatron.Sqlite;

/// <summary>
/// The SQLite <c>PRAGMA locking_mode</c> applied to every opened connection. <see cref="Normal"/> (the default)
/// acquires and releases file locks per transaction, so other processes can open the database between
/// transactions. <see cref="Exclusive"/> takes the database lock on first access and holds it until the
/// connection closes — no other process can open the file meanwhile. Exclusive is the recommended mode for the
/// single-long-lived-writer profile on a network filesystem: it avoids repeated lock churn over the network and
/// matches the rollback-journal modes (<see cref="SqliteJournalMode.Truncate"/>/<see cref="SqliteJournalMode.Delete"/>).
/// </summary>
public enum SqliteLockingMode
{
    /// <summary>Acquire/release locks per transaction (SQLite's default); other processes may open the file between transactions.</summary>
    Normal = 0,

    /// <summary>Hold the database lock for the connection's whole lifetime; no other process can open the file
    /// meanwhile. Recommended for a single long-lived writer on a network share.</summary>
    Exclusive = 1,
}
