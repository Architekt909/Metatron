using Metatron;
using Metatron.Sqlite;

namespace DragonSlime.Composition;

/*
  StoreComposition — the composition root for the encrypted SQLite event store. This is where the
  save-system lesson literally lives: a session's events are written to a real, encrypted-at-rest SQLite
  file, and "loading a save" is just folding that file.

  The key -> password step (a teaching moment). Metatron's IKeyProvider mints/stores raw key bytes; the
  SQLite layer wants a password string. How you bridge the two is consumer policy (adoption-surface spec),
  and here it is deliberately explicit:

        keyProvider.GetOrCreateKey("dragonslime")  ->  32 random bytes (created once, then reused)
        Convert.ToHexString(key)                   ->  the SQLite passphrase

  We use UnprotectedFileKeyProvider — the documented headless path: it stores the key in a sidecar file
  next to the database, with no OS protection. That is exactly right for a sample/CI box with no keyring,
  and exactly wrong for production, where you'd swap in DpapiKeyProvider (Windows), MacKeychainKeyProvider,
  or LibsecretKeyProvider — a one-line change, because it is all behind the IKeyProvider port.

  Because the key lives beside the database, reopening the same file (to resume, replay, or inspect) derives
  the same password and decrypts cleanly; delete the key and the data is unreadable (crypto-erasure).
*/
internal static class StoreComposition
{
    private const string KeyName = "dragonslime";
    private const string KeyDirName = ".dragonslime-keys";

    internal static SqliteEventStore Open(string databasePath, IClock clock, IIdGenerator ids)
    {
        ArgumentException.ThrowIfNullOrEmpty(databasePath);

        #region scenario-open-save
        var fullPath = Path.GetFullPath(databasePath);
        var keyDirectory = Path.Combine(Path.GetDirectoryName(fullPath) ?? ".", KeyDirName);

        // Headless key path: a 32-byte key minted on first use and reused thereafter. Hex-encode it into
        // the SQLite passphrase (see the file header for why this bridge is the consumer's call).
        var keyProvider = new UnprotectedFileKeyProvider(keyDirectory);
        var key = keyProvider.GetOrCreateKey(KeyName);
        var password = Convert.ToHexString(key);

        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = fullPath,
            Password = password,
            Pooling = false, // one process, one session file: pooling buys nothing here
        });

        // The constructor opens the connection and applies migrations synchronously; for our own session
        // file that is exactly what we want.
        return new SqliteEventStore(factory, clock, ids);
        #endregion
    }

    // A save's files: the database and the sidecars SQLite leaves around it (write-ahead log + shared-memory index).
    // Deleting a session means deleting all three; a stale -wal over a fresh file would corrupt reads.
    internal static IReadOnlyList<string> FilesOf(string databasePath) => [databasePath, databasePath + "-wal", databasePath + "-shm"];

    internal static void DeleteDatabaseFiles(string databasePath)
    {
        foreach (var path in FilesOf(databasePath))
            File.Delete(path);
    }
}
