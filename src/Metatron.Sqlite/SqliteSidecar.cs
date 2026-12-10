namespace Metatron.Sqlite;

// The sidecar files SQLite itself keeps beside a database file "<db>": the write-ahead log, its shared-memory index,
// and the rollback journal. The names are SQLite's contract, not ours, so every path this adapter builds to one of
// them comes from here.
internal static class SqliteSidecar
{
    // The write-ahead log, "<db>-wal": in WAL mode, the committed frames not yet checkpointed into the .db.
    internal const string WalSuffix = "-wal";

    // The WAL index, "<db>-shm": shared memory that coordinates WAL readers and the writer.
    internal const string SharedMemorySuffix = "-shm";

    // The rollback journal, "<db>-journal": the undo log of a rollback-journal (non-WAL) transaction.
    internal const string RollbackJournalSuffix = "-journal";

    internal static string WalPath(string databasePath) => databasePath + WalSuffix;

    internal static string SharedMemoryPath(string databasePath) => databasePath + SharedMemorySuffix;

    internal static string RollbackJournalPath(string databasePath) => databasePath + RollbackJournalSuffix;
}
