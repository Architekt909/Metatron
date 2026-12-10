// Sample 03 — Projection (fold).
//
// A projection is a read model: state is a deterministic fold over the event log, never stored as a
// first-class fact. Implement IProjection (Reset + Apply, advancing Position to the applied event's
// Sequence), then `new Replayer(store).Rebuild(projection)` folds every event in order from empty. Because
// the fold is pure and replay is exact, the log stays the single source of truth — the balance is always
// recomputable, never drifts, and survives losing the read model entirely.
//
//   run:  dotnet run
using System.Globalization;
using System.Text.Json;
using Metatron;
using Metatron.Projections;
using Metatron.Samples.ProjectionFold;
using Metatron.Sqlite;

var root = Directory.CreateTempSubdirectory("metatron-sample-03-").FullName;
var dbPath = Path.Combine(root, "ledger.db");
try
{
    var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbPath, Pooling = false, AllowUnencryptedAtRest = true });
    using var store = new SqliteEventStore(factory, new SystemClock(), new GuidIdGenerator());

    // A tiny ledger across two accounts: deposits credit, withdrawals debit. Each is an immutable event under
    // a stable, versioned `kind`; the amount lives in the opaque JSON payload (Metatron never looks inside).
    store.Append(Deposit("acct-1", 100));
    store.Append(Deposit("acct-1", 50));
    store.Append(Deposit("acct-2", 7));
    store.Append(Withdraw("acct-1", 30));
    store.Append(Withdraw("acct-2", 2));

    // Fold the whole log into the read model. Rebuild() = Reset() then Apply() each event in ascending
    // Sequence order — the deterministic recipe behind every projection.
    var balances = new BalanceProjection();
    new Replayer(store).Rebuild(balances);

    Console.WriteLine($"Folded {balances.Position} events into a running balance:");
    foreach (var (account, balance) in balances.Snapshot())
    {
        Console.WriteLine($"  {account}  =  {Money(balance)}");
    }

    // Self-verify: the folded state must equal the balance computed by hand.
    //   acct-1: +100 +50 -30 = 120     acct-2: +7 -2 = 5
    var ok = balances.BalanceOf("acct-1") == 120m
        && balances.BalanceOf("acct-2") == 5m
        && balances.Position == 5;
    if (!ok)
    {
        Console.Error.WriteLine(
            $"SAMPLE 03 FAILED: expected acct-1=120, acct-2=5, position=5; got acct-1={balances.BalanceOf("acct-1")}, " +
            $"acct-2={balances.BalanceOf("acct-2")}, position={balances.Position}.");
        return 1;
    }

    Console.WriteLine("OK: the folded state equals the hand-computed balances, recomputed straight from the log.");
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}

static EventData Deposit(string account, decimal amount) => Movement(account, LedgerKinds.Deposited, amount);
static EventData Withdraw(string account, decimal amount) => Movement(account, LedgerKinds.Withdrawn, amount);

static EventData Movement(string account, string kind, decimal amount) => new()
{
    StreamId = account,
    Kind = kind,
    Payload = JsonSerializer.Serialize(new { amount }),
    SchemaVersion = 1,
};

static string Money(decimal amount) => string.Create(CultureInfo.InvariantCulture, $"${amount}");
