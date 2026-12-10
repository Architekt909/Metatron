// Sample 21 — Transactional checkpoint: exactly-once processing for a co-located read model (ADR-0065).
//
// A durable projection applies an event, then records "processed up to N". Those are normally two writes, so
// a crash between them reprocesses the last event (at-least-once) and corrupts a non-idempotent read model.
// When the read model lives in the same SQLite database as the log, SqliteTransactionalProjectionPump fixes
// this: the consumer's read-model write and the checkpoint advance commit in one transaction. Either both land
// or neither does — genuine exactly-once processing.
//
// This sample builds an account-balance read model (a plain table in Metatron's database) and proves the
// guarantee by simulating a crash: an apply that throws partway through a page. We then show the read model and
// the checkpoint both rolled back (no half-applied page), and a clean re-run catches up exactly once.
//
//   run:  dotnet run
using System.Globalization;
using System.Text.Json;
using Metatron;
using Metatron.Samples.TransactionalCheckpoint;
using Metatron.Sqlite;

var root = Directory.CreateTempSubdirectory("metatron-sample-21-").FullName;
var dbPath = Path.Combine(root, "accounts.db");
var options = new SqliteDatabaseOptions { DataSource = dbPath, Pooling = false, AllowUnencryptedAtRest = true };

// A separate connection to the same database is how a co-located consumer creates and reads its own read-model
// table. The pump writes to this table through its connection inside the atomic transaction; because it is the
// same database file, the table the consumer created here is visible to the pump's writes.
var consumerFactory = new SqliteConnectionFactory(options);

try
{
    const string projectionName = "read-model.balances";

    using var store = new SqliteEventStore(new SqliteConnectionFactory(options), new SystemClock(), new GuidIdGenerator());

    // The consumer owns its read-model schema. Create the balances table once (the store's migrations created
    // the events/checkpoints tables; this table is purely the consumer's).
    CreateBalancesTable();

    #region scenario-transactional-pump
    var checkpoints = new SqliteCheckpointStore(store);
    var pump = new SqliteTransactionalProjectionPump(store, checkpoints);

    // The apply: fold one "account.credited.v1" event into the balances table, writing only through the
    // pump's transaction context so the write joins the same atomic unit as the checkpoint advance.
    void Apply(EventEnvelope @event, SqliteProjectionContext ctx)
    {
        var (account, amount) = ParseCredit(@event.Payload);
        using var cmd = ctx.Command();
        // The first credit inserts the account's row; later credits add to it (an upsert on the primary key).
        cmd.CommandText =
            """
            INSERT INTO balances (account, total) VALUES ($account, $amount)
            ON CONFLICT (account) DO UPDATE SET total = total + $amount;
            """;
        cmd.Parameters.AddWithValue("$account", account);
        cmd.Parameters.AddWithValue("$amount", amount);
        cmd.ExecuteNonQuery();
    }

    // --- Run #1: append three credits, pump them in. apply + checkpoint commit atomically per page. ---
    Append(store, "alice", 10);
    Append(store, "bob", 5);
    Append(store, "alice", 20);
    var head1 = pump.RunToHead(projectionName, Apply);
    #endregion
    Console.WriteLine($"Run #1: pumped to seq {head1}. alice={Balance("alice")}, bob={Balance("bob")}, checkpoint={checkpoints.GetPosition(projectionName)}.");

    // --- Run #2 (crash): append two more, but the apply throws on the second new event. ---
    // Both new events (seq 4 + 5) land in one page, so they share one transaction. The first new event's write
    // (alice += 100) executes inside that transaction; the throw on the second aborts it — so neither write nor
    // the checkpoint advance commits. This is the moment the guarantee is proven.
    Append(store, "alice", 100); // seq 4
    Append(store, "bob", 1);     // seq 5 — the poison
    var crashed = false;
    try
    {
        pump.RunToHead(projectionName, (e, ctx) =>
        {
            var (account, _) = ParseCredit(e.Payload);
            if (string.Equals(account, "bob", StringComparison.Ordinal) && e.Sequence == 5)
                throw new SimulatedCrashException();
            Apply(e, ctx);
        });
    }
    catch (SimulatedCrashException)
    {
        // Only the simulated crash counts as the crash: a genuine pump failure propagates instead of being
        // mistaken for it.
        crashed = true;
    }

    Console.WriteLine($"Run #2 (crash): alice={Balance("alice")}, bob={Balance("bob")}, checkpoint={checkpoints.GetPosition(projectionName)}: the page rolled back atomically.");

    // --- Run #3 (recover): pump again cleanly. The durable checkpoint is still 3, so the pump re-reads seq 4+5
    // and applies them exactly once — alice never double-counts the +100 that the crashed run partially wrote. ---
    var head3 = pump.RunToHead(projectionName, Apply);
    Console.WriteLine($"Run #3 (recover): pumped to seq {head3}. alice={Balance("alice")}, bob={Balance("bob")}, checkpoint={checkpoints.GetPosition(projectionName)}.");

    // Self-verify the whole story:
    //  • after run #1: alice=30, bob=5, checkpoint=3;
    //  • after the crash: unchanged (30/5/3) — the page neither applied nor advanced;
    //  • after recovery: alice=130 (30 + 100, counted once), bob=6, checkpoint=5.
    var ok = crashed
        && head1 == 3
        && Balance("alice") == 130
        && Balance("bob") == 6
        && checkpoints.GetPosition(projectionName) == 5
        && head3 == 5;
    if (!ok)
    {
        Console.Error.WriteLine(
            $"SAMPLE 21 FAILED: crashed={crashed}, head1={head1}, alice={Balance("alice")}, bob={Balance("bob")}, " +
            $"checkpoint={checkpoints.GetPosition(projectionName)}, head3={head3} (expected crashed=true, head1=3, alice=130, bob=6, checkpoint=5, head3=5).");
        return 1;
    }

    Console.WriteLine("OK: the crashed page rolled back read-model AND checkpoint together; the recovery applied each event exactly once.");
    return 0;

    // Creates the consumer-owned balances read-model table inside Metatron's database (idempotent).
    void CreateBalancesTable()
    {
        using var connection = consumerFactory.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS balances (account TEXT PRIMARY KEY, total INTEGER NOT NULL);";
        cmd.ExecuteNonQuery();
    }

    // Reads an account's current balance from the read-model table (0 when the account has no row yet).
    long Balance(string account)
    {
        using var connection = consumerFactory.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT total FROM balances WHERE account = $account;";
        cmd.Parameters.AddWithValue("$account", account);
        var result = cmd.ExecuteScalar();
        return result is null or DBNull ? 0 : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }
}
finally
{
    Directory.Delete(root, recursive: true);
}

// Appends an "account.credited.v1" event: opaque JSON the read model interprets, the log never does.
static void Append(SqliteEventStore store, string account, long amount) =>
    store.Append(new EventData
    {
        StreamId = $"account-{account}",
        Kind = "account.credited.v1",
        Payload = $$"""{"account":"{{account}}","amount":{{amount}}}""",
        SchemaVersion = 1,
    });

// Parses the opaque credit payload — the consumer's schema, never Metatron's.
static (string Account, long Amount) ParseCredit(string payload)
{
    using var doc = JsonDocument.Parse(payload);
    var credit = doc.RootElement;
    return (credit.GetProperty("account").GetString() ?? throw new FormatException("missing account"),
            credit.GetProperty("amount").GetInt64());
}
