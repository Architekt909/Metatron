// The out-of-process worker for CrossProcessChainTests (tests/Metatron.Tests), the only cross-process test of the
// tamper-evident hash chain (ADR-0017). The chain is a single GLOBAL backward link, so it must stay intact when
// several OS processes append to the same encrypted file at once. The append gate (lock (_writeGate)) is in-process
// only; what serializes cross-process writers is SQLite's own write lock, taken up front by BEGIN IMMEDIATE, and the
// chain predecessor must be read from the COMMITTED head under that lock, never from a per-process cache. Threads in
// one process cannot reproduce that race, so the test launches several copies of this program.
//
// It is a consumer of the published surface, so it wires the adapter's real SystemClock and GuidIdGenerator (the
// no-wall-clock / no-Guid rules bind the Metatron core, not its consumers). Never packaged (IsPackable=false).
//
// Usage (the test is the only caller):
//   append       <dbPath> <keyDir> <count> <label>   append <count> events with the synchronous Append
//   append-async <dbPath> <keyDir> <count> <label>   the same through `await AppendAsync(...)` (ADR-0073)
//   migrate-raw-key <dbPath> <password> <hexRawKey>  migrate to a raw key, printing MIGRATING first and MIGRATED when finished
//                                                    (ADR-0102); the test kills it between the two
// Exit codes: 0 every event committed (or the migration finished); 1 an append failed (one line on stderr says why);
// 2 usage error.

using System.Globalization;
using System.Security.Cryptography;
using Metatron;
using Metatron.Sqlite;
using Microsoft.Data.Sqlite;

return args switch
{
    ["append", var dbPath, var keyDir, var countText, var label] when TryParseCount(countText, out var count) =>
        await AppendAll(dbPath, keyDir, count, label, viaAsyncApi: false),
    ["append-async", var dbPath, var keyDir, var countText, var label] when TryParseCount(countText, out var count) =>
        await AppendAll(dbPath, keyDir, count, label, viaAsyncApi: true),
    ["migrate-raw-key", var dbPath, var password, var hexKey] => await MigrateToRawKey(dbPath, password, hexKey),
    _ => Usage(),
};

// Appends `count` events to the file-backed, encrypted WAL store. The chain key and the payload key come from ONE
// file-backed key provider over keyDir, so every process mints or reads the SAME metatron-chain HMAC key; without
// that, hashes from different processes would not be comparable and a "forked chain" would mean nothing.
//
// A forked chain surfaces here as the store's "Sequence prediction diverged" InvalidOperationException. The catches
// are the failures an append against a real encrypted file can raise; each becomes exit 1 with one stderr line the
// test quotes. Anything else is a defect in this program or the store, and is left to crash with its stack trace,
// which the test also captures.
static async Task<int> AppendAll(string dbPath, string keyDir, int count, string label, bool viaAsyncApi)
{
    try
    {
        using var store = OpenStore(dbPath, keyDir);
        for (var i = 0; i < count; i++)
        {
            var data = new EventData
            {
                StreamId = label,
                Kind = "fork.v1",
                Payload = $$"""{"i":{{i}}}""",
                SchemaVersion = 1,
            };

            if (viaAsyncApi)
            {
                await store.AppendAsync(data);
            }
            else
            {
                store.Append(data);
            }
        }
    }
    catch (InvalidOperationException ex)
    {
        return Fail(label, ex);
    }
    catch (SqliteException ex)
    {
        return Fail(label, ex);
    }
    catch (IOException ex)
    {
        return Fail(label, ex);
    }
    catch (UnauthorizedAccessException ex)
    {
        return Fail(label, ex);
    }
    catch (CryptographicException ex)
    {
        return Fail(label, ex);
    }

    return 0;
}

// Runs the raw-key migration against the file and reports only its start and its end, so the parent test can kill the
// process inside the migration and prove the kill landed before the end (ADR-0102). The hex key is test data, not a real secret.
static async Task<int> MigrateToRawKey(string dbPath, string password, string hexKey)
{
    Console.WriteLine("MIGRATING");
    await Console.Out.FlushAsync();
    var source = new SqliteDatabaseOptions { DataSource = dbPath, Password = password, Pooling = false };
    await SqliteEventStore.MigrateToRawKeyAsync(source, Convert.FromHexString(hexKey));
    Console.WriteLine("MIGRATED");
    await Console.Out.FlushAsync();
    return 0;
}

// Opens the encrypted, file-backed WAL store with crypto-shredding (payloadKeyProvider) and a keyed chain
// (chainKeyProvider), both over the SAME unprotected key directory: the first writer wins the atomic key-file create
// and every process reads the same keys afterwards. Pooling=false releases the file deterministically on dispose;
// JournalMode=Wal is the cross-process concurrency mode under test.
static SqliteEventStore OpenStore(string dbPath, string keyDir)
{
    var options = new SqliteDatabaseOptions
    {
        DataSource = dbPath,
        // A test fixture value, not a secret: the file is a throwaway temp database, and CrossProcessChainTests opens
        // it with the same literal. Every process must use one passphrase to open one encrypted file.
        Password = "fork-pw",
        Pooling = false,
        JournalMode = SqliteJournalMode.Wal,
        // Longer than the 30 s default because this race is contention by design: on a loaded machine one worker can wait
        // past the default and get the retryable StoreBusyException (ADR-0062), which says nothing about a forked chain.
        BusyTimeoutMs = 120_000,
    };

    var keys = new UnprotectedFileKeyProvider(keyDir);
    return new SqliteEventStore(
        new SqliteConnectionFactory(options),
        new SystemClock(),
        // UUIDv7 ids: the events.id column is UNIQUE, so ids must be unique ACROSS processes, which a per-process
        // counter would not be.
        new GuidIdGenerator(),
        chainKeyProvider: keys,
        payloadKeyProvider: keys);
}

static bool TryParseCount(string text, out int count) =>
    int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out count) && count > 0;

static int Fail(string label, Exception ex)
{
    Console.Error.WriteLine($"[{label}] {ex.GetType().Name}: {ex.Message}");
    return 1;
}

static int Usage()
{
    Console.Error.WriteLine("usage: append|append-async <dbPath> <keyDir> <count> <label>   (count is a positive integer)");
    return 2;
}
