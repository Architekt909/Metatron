// Sample 20 — Durable physical replication + restore-on-boot (ADR-0029).
//
// Ephemeral cloud compute wipes the local disk on every restart. This shows Metatron surviving that: a
// background pump ships the encrypted store's physical WAL bytes to a durable sink, and on boot
// RestoreFromArchiveAsync rebuilds the database from them. The shipped bytes are SQLite's own ciphertext
// frames copied verbatim — never the logical events — so at-rest encryption and the tamper-evident chain
// survive byte-for-byte (a logical ship-and-replay would re-chain the log and leak plaintext to the archive).
//
//   run:  dotnet run
using Metatron;
using Metatron.Sqlite;

var root = Directory.CreateTempSubdirectory("metatron-sample-20-").FullName;
var dbPath = Path.Combine(root, "ledger.db");
var keyDir = Path.Combine(root, "keys");
var archiveDir = Path.Combine(root, "archive");

// The page-encryption password. The restored file is the same ciphertext, so the reopen must use the same one.
const string PagePassword = "sample-20-pw";

#region replicating-options
// The durable archive (here a local directory; in the cloud a mounted share or an Azure Blob / S3 sink that
// follows the same put-base / append-frames contract) and the key source (a plain-file provider for the demo:
// use DpapiKeyProvider / MacKeychainKeyProvider / DelegateKeyProvider with a real secret in production).
#region scenario-replication-setup
var sink = new FileSystemReplicationSink(archiveDir);
var keys = new UnprotectedFileKeyProvider(keyDir);

SqliteDatabaseOptions ReplicatingOptions() => new()
{
    DataSource = dbPath,
    Password = PagePassword,
    Pooling = false,
    ReplicationSink = sink,
};
#endregion

// The notifier drives the replication pump (its Subscribe wakes the pump on each append). Teardown order:
// SqliteEventStore.Dispose drains the notifier before it closes its connection (ADR-0049), so disposing the
// store first (as section 1 does) is safe: no in-flight notifier callback can touch a closed store; disposing
// the notifier first is also safe. Only the replicating store uses it (the reopened store below has none),
// and it lives to the end of the program.
await using var notifier = new EventNotifier();
#endregion
try
{
    #region replicate
    // 1) Run a replicating, encrypted store and append. The pump ships the WAL bytes in the background; Dispose
    //    tries one last flush (and drains the notifier). Dispose returns even when that flush fails, so check below.
    #region scenario-replicating-store
    var store = new SqliteEventStore(new SqliteConnectionFactory(ReplicatingOptions()),
        new SystemClock(), new GuidIdGenerator(), notifier: notifier, chainKeyProvider: keys, payloadKeyProvider: keys);
    #endregion
    using (store)
    {
        for (var i = 1; i <= 100; i++)
            store.Append(new EventData { StreamId = "orders", Kind = "order.placed.v1", Payload = $$"""{"id":{{i}}}""", SchemaVersion = 1 });
        Console.WriteLine($"Appended {store.LastSequence} encrypted events; replicating to {archiveDir}.");
    }
    #endregion

    #region shutdown-check
    // The closed store still reports how far its last flush got. Release the disk only when the pump has no fault and
    // every event the store holds is in the sink. Otherwise keep the disk, and fix the sink or copy the file by hand.
    var final = store.GetReplicationStatus()!;
    if (final.IsFaulted || final.DurableSequence < final.LastSequence)
    {
        Console.Error.WriteLine(
            $"SAMPLE 20 FAILED: the archive holds events up to {final.DurableSequence} of {final.LastSequence} " +
            $"after the close ({final.FaultMessage ?? "no fault reported"}). Keep the local disk.");
        return 1;
    }

    Console.WriteLine($"Closed with the archive current: events up to {final.DurableSequence} of {final.LastSequence} are in the sink.");
    #endregion

    // 2) Simulate the wiped ephemeral disk: delete the local database entirely.
    foreach (var sidecar in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
    {
        if (File.Exists(sidecar))
            File.Delete(sidecar);
    }

    Console.WriteLine($"Deleted the database and its -wal and -shm files; the archive in {archiveDir} is untouched.");

    #region restore
    // 3) Restore from the durable archive, reopen, and verify the tamper-evident chain (fail closed if broken).
    #region scenario-restore
    var restored = await SqliteEventStore.RestoreFromArchiveAsync(ReplicatingOptions());
    using (var reopened = new SqliteEventStore(
               new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbPath, Password = PagePassword, Pooling = false }),
               new SystemClock(), new GuidIdGenerator(), chainKeyProvider: keys, payloadKeyProvider: keys))
    #endregion
    {
        var count = reopened.ReadFrom(0).Count;
        var valid = reopened.VerifyIntegrity().IsValid;

        // VerifyIntegrity checks the stored ciphertext and needs no payload key. Decrypt a payload too: that proves this
        // host can reach every key the payloads need, including a per-stream key held outside the file.
        var firstPayload = reopened.ReadStream("orders")[0].Payload;
        Console.WriteLine($"Restored={restored}: {count} events recovered, integrity valid={valid}, first payload {firstPayload}.");
        if (!restored || count != 100 || !valid || firstPayload != """{"id":1}""")
        {
            Console.Error.WriteLine("SAMPLE 20 FAILED: the ledger did not survive the wipe + restore.");
            return 1;
        }
    }
    #endregion

    Console.WriteLine("OK: the encrypted ledger was restored from its WAL archive after its database files were deleted.");
    return 0;
}
finally
{
    // Best-effort: a leftover temp directory is harmless, so a failed delete is ignored, but only for the two
    // file-system failures a delete can raise; anything else still surfaces.
    try
    {
        Directory.Delete(root, recursive: true);
    }
    catch (IOException)
    {
    }
    catch (UnauthorizedAccessException)
    {
    }
}
