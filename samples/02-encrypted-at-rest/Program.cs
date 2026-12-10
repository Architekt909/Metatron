// Sample 02 — Encrypted at rest.
//
// The log is the source of truth, so it had better be encrypted on disk. Metatron's SQLite substrate
// encrypts the whole file (events, snapshots, checkpoints, wrapped keys) at rest via SQLite3MultipleCiphers:
// set SqliteDatabaseOptions.Password and every page is encrypted. This sample proves the two halves of that
// contract:
//   - With the right key, the log round-trips across a dispose/reopen.
//   - With the wrong key, the store fails closed at open with an actionable StoreOpenException whose Failure is
//     NotADatabaseOrWrongKey: never the raw "file is not a database" vendor message, and never silent garbage.
//
//   run:  dotnet run
using Metatron;
using Metatron.Sqlite;

// A throwaway directory for the encrypted demo database (deleted at the end). A real app picks a durable path.
var root = Directory.CreateTempSubdirectory("metatron-sample-02-").FullName;
var dbPath = Path.Combine(root, "vault.db");

// The encryption key. For a demo we hand a literal Password to SqliteDatabaseOptions; in production you keep
// the key out of source and out of shell history — mint/fetch it from an OS-backed IKeyProvider
// (DpapiKeyProvider on Windows, MacKeychainKeyProvider on macOS, LibsecretKeyProvider on Linux) and pass its
// bytes. UnprotectedFileKeyProvider exists for containers/CI with no OS keystore (the name is the warning).
const string rightKey = "correct horse battery staple";
const string wrongKey = "tr0ub4dor&3";

try
{
    // --- Phase 1: open encrypted, append, dispose. ---
    var opened = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbPath, Password = rightKey, Pooling = false });
    using (var store = new SqliteEventStore(opened, new SystemClock(), new GuidIdGenerator()))
    {
        store.Append(new EventData { StreamId = "vault", Kind = "secret.stored.v1", Payload = """{"note":"the eagle lands at dawn"}""", SchemaVersion = 1 });
        store.Append(new EventData { StreamId = "vault", Kind = "secret.stored.v1", Payload = """{"note":"bring two coffees"}""", SchemaVersion = 1 });
    }
    Console.WriteLine($"Wrote 2 encrypted events to {dbPath} and closed the store.");

    // --- Phase 2: reopen WITH the right key — the data round-trips. ---
    var reopenedRight = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbPath, Password = rightKey, Pooling = false });
    int readBack;
    using (var store = new SqliteEventStore(reopenedRight, new SystemClock(), new GuidIdGenerator()))
    {
        var events = store.ReadFrom();
        readBack = events.Count;
        Console.WriteLine($"Reopened with the right key; read back {readBack} events:");
        foreach (var e in events)
        {
            Console.WriteLine($"  #{e.Sequence}  {e.Kind}  ->  {e.Payload}");
        }
    }

    // --- Phase 3: reopen with the wrong key — must fail closed, actionably. ---
    // The wrong key surfaces on the first page access (the WAL PRAGMA during open), which runs inside the
    // SqliteEventStore constructor via factory.Open(). The factory translates the e_sqlite3mc SQLITE_NOTADB
    // (26) into an actionable StoreOpenException (an InvalidOperationException) at the library boundary, whose
    // Failure says why, so a consumer never has to decode a raw vendor message. We assert we caught exactly that,
    // and that the message is actionable.
    #region wrong-key
    var reopenedWrong = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbPath, Password = wrongKey, Pooling = false });
    var failedClosed = false;
    string? caughtMessage = null;
    try
    {
        using var store = new SqliteEventStore(reopenedWrong, new SystemClock(), new GuidIdGenerator());
        // If construction somehow succeeds, force a read so a (hypothetical) lazy failure still surfaces here.
        _ = store.ReadFrom();
    }
    catch (StoreOpenException ex) when (ex.Failure == StoreOpenFailure.NotADatabaseOrWrongKey)
    {
        failedClosed = true;
        caughtMessage = ex.Message;
        Console.WriteLine($"Reopen with the wrong key failed closed, as it must:\n  {ex.Message}");
    }
    #endregion

    // Self-verify the two invariants this sample teaches.
    if (readBack != 2)
    {
        Console.Error.WriteLine($"SAMPLE 02 FAILED: expected 2 events to round-trip under the right key; got {readBack}.");
        return 1;
    }
    if (!failedClosed)
    {
        Console.Error.WriteLine("SAMPLE 02 FAILED: opening with the WRONG key did not throw, so encryption is not failing closed.");
        return 1;
    }
    // The actionable error must NOT be the bare vendor "file is not a database" string; it must mention the
    // key/Password so the operator knows what to fix.
    if (caughtMessage is null || caughtMessage.Contains("file is not a database", StringComparison.OrdinalIgnoreCase)
        || !caughtMessage.Contains("Password", StringComparison.OrdinalIgnoreCase))
    {
        Console.Error.WriteLine($"SAMPLE 02 FAILED: wrong-key error was not the actionable, translated message: {caughtMessage}");
        return 1;
    }

    Console.WriteLine("OK: encrypted at rest. It round-trips with the key; the wrong key fails closed with an actionable error.");
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}
