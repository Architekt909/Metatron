// Sample 18 — Configurable journaling + the network-filesystem WAL guard (ADR-0028).
//
// WAL is the right journal on a local disk, but it is unsafe on a network filesystem (SMB/CIFS/NFS): SQLite's
// write-ahead log coordinates readers and the writer through shared memory the network layer doesn't provide,
// so it can silently corrupt the log. This sample shows both halves of the feature:
//   1. The recommended network-share profile — JournalMode=Truncate + LockingMode=Exclusive (a single
//      long-lived writer) — round-trips an append -> read -> VerifyIntegrity.
//   2. The guard: opening WAL on a path detected to be on a network filesystem is refused with an actionable
//      InvalidOperationException. (Demonstrated on Windows via a UNC path, where detection is syntactic and
//      offline; elsewhere network detection needs a real mount, so the demo notes that and skips.)
//
//   run:  dotnet run
using Metatron;
using Metatron.Sqlite;

var root = Directory.CreateTempSubdirectory("metatron-sample-18-").FullName;
var dbPath = Path.Combine(root, "orders.db");

try
{
    #region network-profile
    // 1) The network-share profile: a single long-lived writer with a Truncate rollback journal + Exclusive
    //    locking. The store routes its reads through that one connection, so it works where WAL cannot.
    #region scenario-network-profile
    var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
    {
        DataSource = dbPath,
        Pooling = false,
        AllowUnencryptedAtRest = true,
        JournalMode = SqliteJournalMode.Truncate,
        LockingMode = SqliteLockingMode.Exclusive,
    });
    #endregion
    #endregion
    using (var store = new SqliteEventStore(factory, new SystemClock(), new GuidIdGenerator()))
    {
        store.Append(new EventData { StreamId = "orders", Kind = "order.placed.v1", Payload = """{"id":1}""", SchemaVersion = 1 });
        store.Append(new EventData { StreamId = "orders", Kind = "order.shipped.v1", Payload = """{"id":1}""", SchemaVersion = 1 });

        var count = store.ReadFrom(0).Count;
        var valid = store.VerifyIntegrity().IsValid;
        Console.WriteLine($"Network-share profile (Truncate + Exclusive): {count} events, integrity valid={valid}.");
        if (count != 2 || !valid)
        {
            Console.Error.WriteLine("SAMPLE 18 FAILED: the Truncate + Exclusive profile did not round-trip.");
            return 1;
        }
    }

    // 2) The guard: WAL on a network filesystem is refused with an actionable InvalidOperationException, which
    //    this sample recognizes by its message. On Windows a UNC path is detected syntactically (offline — no
    //    real share needed); elsewhere it needs a real mount.
    if (OperatingSystem.IsWindows())
    {
        #region scenario-wal-guard
        var guardFired = false;
        #region network-guard
        try
        {
            _ = new SqliteConnectionFactory(new SqliteDatabaseOptions
            {
                DataSource = @"\\nonexistent-server\share\metatron.db",
                JournalMode = SqliteJournalMode.Wal,
                AllowUnencryptedAtRest = true,
            });
        }
        catch (StoreOpenException ex) when (ex.Failure == StoreOpenFailure.NetworkFilesystem)
        {
            guardFired = true;
            Console.WriteLine("Guard refused WAL on a UNC network path with an actionable error:");
            Console.WriteLine("  " + ex.Message);
        }
        #endregion
        #endregion

        if (!guardFired)
        {
            Console.Error.WriteLine("SAMPLE 18 FAILED: WAL on a UNC network path was not refused.");
            return 1;
        }
    }
    else
    {
        Console.WriteLine("Guard demo skipped on this OS (network detection needs a real mount; the offline UNC path is Windows-only).");
        Console.WriteLine("OK: configurable journaling round-trips on a single writer. (Run this sample on Windows to see WAL on a network path refused.)");
        return 0;
    }

    Console.WriteLine("OK: configurable journaling round-trips on a single writer, and WAL-on-network is guarded.");
    return 0;
}
finally
{
    // The directory holds the database and its rollback journal (the Truncate profile writes a -journal file,
    // not WAL sidecars).
    Directory.Delete(root, recursive: true);
}
