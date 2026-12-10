using Metatron;
using Metatron.Sqlite;

namespace MetatronGameKit.Composition;

/*
  EncryptedStoreBuilder — the one place a game opens its encrypted SQLite event store. Lifted from
  DragonSlime's StoreComposition (samples/DragonSlime/Composition/StoreComposition.cs) and extended for
  the features Ink & Echo needs. See ADR-0080.

  What a game dev is actually wiring here (this is the point of the sample — read it):

    * The key -> password bridge. Metatron's IKeyProvider hands you raw key bytes; the SQLite layer wants a
      password string for its at-rest encryption. Bridging the two is your policy, and we do it explicitly:
      GetOrCreateKey(atRestKeyName) mints 32 random bytes once (reused forever after), and Convert.ToHexString
      turns them into the passphrase. Reopen the same file with the same key and it decrypts; lose the key and
      the whole database is unreadable ciphertext (crypto-erasure at the coarsest grain).

    * chainKeyProvider — turns on the tamper-evident hash chain (a keyed HMAC over every event). This is what
      makes VerifyIntegrity()/VerifyHead() able to prove the log wasn't edited behind the game's back. You want
      this whenever "has someone tampered with the save?" is a question worth answering — here it is a game
      mechanic (the Ledger Oath). The store fetches its chain key from this provider under the name
      "metatron-chain".

    * payloadKeyProvider — turns on per-stream payload encryption, which is the prerequisite for crypto-
      shredding: each stream's payloads are encrypted under a key derived from a per-scope key-encryption key,
      so destroying that one key makes just that stream's payloads unrecoverable while the rest stay readable.
      That is how a game can truly erase one chapter (the shred mechanic) without rewriting the append-only log.
      The store fetches "metatron-payload-master" and per-scope "metatron-scope-kek:<scope>" keys from it.

    We hand the same provider in for both roles (as sample 20 does): one key store, distinct key names, no
    collision — which is why our at-rest key name must not start with "metatron-".

    * notifier — an IEventNotifier the store pokes after every append. Its one job here is to wake the
      replication pump so the durable vault (below) ships new events promptly. Pass one whenever you use a
      ReplicationSink.

    * replicationSink — an optional durable target (a FileSystemReplicationSink writing to a sibling ".vault"
      folder). With it, the store continuously ships its write-ahead-log frames to that folder, so the save can
      be restored even after the primary file is deleted (restore-on-boot). Null = no vault.

  Pooling=false is deliberate and load-bearing on Windows: a pooled connection handle can outlive Dispose and
  keep a lock on the file, which would break the "delete the save" tour beat. One process + one session file
  gains nothing from pooling anyway.
*/
internal static class EncryptedStoreBuilder
{
    // Opens (creating + migrating if needed) the encrypted store for a game campaign. The caller owns the
    // returned store and must dispose it before touching the database files (Dispose final-flushes the
    // replication pump and drains the notifier while the connection is still open).
    internal static SqliteEventStore Open(
        string databasePath,
        IKeyProvider keyProvider,
        string atRestKeyName,
        IClock clock,
        IIdGenerator ids,
        IEventNotifier? notifier = null,
        IDurableReplicationSink? replicationSink = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(databasePath);
        ArgumentException.ThrowIfNullOrEmpty(atRestKeyName);
        ArgumentNullException.ThrowIfNull(keyProvider);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(ids);

        var factory = new SqliteConnectionFactory(DatabaseOptions(databasePath, keyProvider, atRestKeyName, replicationSink));

        // The constructor opens the connection and applies migrations synchronously — exactly what we want for
        // our own campaign file. chainKeyProvider + payloadKeyProvider light up integrity-verify and shredding.
        return new SqliteEventStore(
            factory,
            clock,
            ids,
            notifier: notifier,
            chainKeyProvider: keyProvider,
            payloadKeyProvider: keyProvider);
    }

    // The connection options for a game's encrypted save. Open builds them here, and so does a game restoring the
    // save from its vault (SqliteEventStore.RestoreFromArchiveAsync takes the same options): a restored file is
    // readable only if it is rebuilt under the exact password the store later opens it with, so the password is
    // derived in this one place and the two can never disagree.
    internal static SqliteDatabaseOptions DatabaseOptions(
        string databasePath,
        IKeyProvider keyProvider,
        string atRestKeyName,
        IDurableReplicationSink? replicationSink)
    {
        ArgumentException.ThrowIfNullOrEmpty(databasePath);
        ArgumentException.ThrowIfNullOrEmpty(atRestKeyName);
        ArgumentNullException.ThrowIfNull(keyProvider);

        var fullPath = Path.GetFullPath(databasePath);

        // The at-rest passphrase: hex of a 32-byte key minted once and reused. The name is game-owned and
        // deliberately outside the store's own "metatron-*" key namespace so one provider can serve every role.
        var password = Convert.ToHexString(keyProvider.GetOrCreateKey(atRestKeyName));

        return new SqliteDatabaseOptions
        {
            DataSource = fullPath,
            Password = password,
            Pooling = false,
            ReplicationSink = replicationSink,
        };
    }

    // The sidecar files SQLite leaves around a database: the write-ahead log (-wal) and the shared-memory index
    // (-shm). Deleting a save means deleting all three; a stale -wal over a fresh file would corrupt reads.
    // Only deletes what exists (a fresh campaign may have no -wal/-shm yet), so it is safe to call unconditionally.
    internal static void DeleteDatabaseFiles(string databasePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(databasePath);
        foreach (var path in new[] { databasePath, databasePath + "-wal", databasePath + "-shm" })
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
