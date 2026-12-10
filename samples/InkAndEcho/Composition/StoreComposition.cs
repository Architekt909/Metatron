using Metatron;
using Metatron.Sqlite;
using MetatronGameKit.Composition;

namespace InkAndEcho.Composition;

/*
  StoreComposition — where Ink & Echo opens its ONE encrypted database (= one campaign). It just names the
  game's keys and hands off to the kit's EncryptedStoreBuilder, which wires the tamper-evident chain
  (chainKeyProvider), per-stream payload encryption for shredding (payloadKeyProvider), the notifier that
  drives replication, and — when a vault is in play — a FileSystemReplicationSink writing to a sibling folder.

  The vault directory is deliberately a sibling of the save ("mybook.db.vault/"), never inside a path the
  "delete the save" tour beat removes — so restore-on-boot always has its copy to resurrect from.
*/
internal static class StoreComposition
{
    // The at-rest key's name — outside Metatron's own "metatron-*" key namespace, so one provider serves the
    // at-rest password AND the chain AND the payload keys without collision.
    internal const string AtRestKeyName = "inkandecho-atrest";

    // The snapshot cache's OWN key, separate from the at-rest key on purpose (ADR-0090): a shred
    // destroys this one and leaves the log's key alone, which is what makes a stale snapshot unreadable on a vault
    // replica the local purge cannot reach.
    internal const string SnapshotKeyName = "inkandecho-snapshot";

    internal static SqliteEventStore Open(
        string databasePath,
        IKeyProvider keyProvider,
        IClock clock,
        IIdGenerator ids,
        IEventNotifier? notifier = null,
        IDurableReplicationSink? replicationSink = null) =>
        EncryptedStoreBuilder.Open(databasePath, keyProvider, AtRestKeyName, clock, ids, notifier, replicationSink);

    internal static void DeleteDatabaseFiles(string databasePath) => EncryptedStoreBuilder.DeleteDatabaseFiles(databasePath);

    // The Archivist's vault: a sibling folder next to the save (never inside it).
    internal static string VaultDirectory(string databasePath) => databasePath + ".vault";

    // Remove the save's vault, so a new book at the same path is not restored from the one it replaces.
    internal static void DeleteVault(string databasePath) => DeleteFolderIfPresent(VaultDirectory(databasePath));

    // Remove the save's sidecar key folder. Only for a throwaway save: without its keys a save is unreadable.
    internal static void DeleteKeyDirectory(string databasePath) =>
        DeleteFolderIfPresent(KeystoreSelector.KeyDirectory(databasePath));

    // Recursive, and only when the folder exists, so it is safe on a save that never made one.
    private static void DeleteFolderIfPresent(string directory)
    {
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

    // Rebuild the save file from its vault (after the primary was deleted). Returns false when the vault holds
    // no usable copy (⇒ the caller shows fresh-start fiction); throws IncompleteRestoreException on a torn
    // archive (⇒ the caller translates it to fiction, never a raw stack trace). The options come from the kit's
    // EncryptedStoreBuilder.DatabaseOptions, the same place Open builds them, so the reconstructed file is
    // rebuilt under the password the store opens it with and is readable immediately.
    internal static Task<bool> RestoreFromVaultAsync(string databasePath, IKeyProvider keyProvider, string vaultDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(databasePath);
        ArgumentNullException.ThrowIfNull(keyProvider);

        var options = EncryptedStoreBuilder.DatabaseOptions(
            databasePath,
            keyProvider,
            AtRestKeyName,
            new FileSystemReplicationSink(vaultDirectory));

        return SqliteEventStore.RestoreFromArchiveAsync(options);
    }
}
