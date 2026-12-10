// Metatron quickstart (ADR-0016): the whole tour in one file, against a real encrypted SQLite store.
// Run it:  dotnet run --project samples/Quickstart
//
// It prints a guided, plain-language walkthrough and then leaves its database on disk, so you can open it
// with the read-only `metatron` inspector afterwards (the exact command is printed at the very end).
//
// The six ideas it demonstrates, in order:
//   1. append      — events go into an append-only, encrypted-at-rest log
//   2. projection  — state is a fold over events
//   3. time-travel — rebuild the exact state as of any past sequence (ADR-0009)
//   4. snapshot    — accelerate rebuilds; survive log truncation (ADR-0007)
//   5. notifier    — projections keep themselves current without polling (ADR-0008 + ADR-0015)
//   6. trace       — the NDJSON flight-recorder format behind the replay oracle (ADR-0002)

using System.Globalization;
using System.Text.Json;
using Metatron;
using Metatron.Projections;
using Metatron.Samples.Quickstart;
using Metatron.Snapshots;
using Metatron.Sqlite;
using Metatron.Trace;

// Exit codes: 0 is a completed tour. A self-check that fails is 1, as in every numbered sample. A database
// path the tour cannot use is 2, the runtime-failure code of the `metatron` inspector and the game kit: the
// tour could not start, and no self-check ran.
const int ExitSelfCheckFailed = 1;
const int ExitBadDatabasePath = 2;

// --- composition root: the consumer wires the ports (Metatron has no DI, no host, no Main of its own).
// The log is written to the directory you run this from (so it's easy to find and to inspect afterwards);
// pass a path as the first argument to put it elsewhere. GetFullPath makes the printed path absolute.
var requestedPath = args.Length > 0 ? args[0] : "metatron-quickstart.db";
string dbPath;
try
{
    dbPath = Path.GetFullPath(requestedPath);
}
catch (Exception ex) when (ex is ArgumentException or PathTooLongException)
{
    return BadDatabasePath($"\"{requestedPath}\" is not a usable file path ({ex.Message}).");
}

var databaseDirectory = Path.GetDirectoryName(dbPath);
if (Directory.Exists(dbPath))
    return BadDatabasePath($"\"{dbPath}\" is a directory. Pass the path of a database file, for example \"{Path.Combine(dbPath, "metatron-quickstart.db")}\".");
if (databaseDirectory is null || !Directory.Exists(databaseDirectory))
    return BadDatabasePath($"The directory \"{databaseDirectory ?? dbPath}\" does not exist. Create it first, or pass a path in an existing directory.");

// The flight-recorder trace written in step 6. The `.local.ndjson` suffix matches the repo's gitignore
// rule for runtime traces, so this demo artifact never gets committed by accident.
var tracePath = Path.ChangeExtension(dbPath, ".local.ndjson");

// Start from a clean slate so the tour's numbers are identical on every run. We delete the previous
// database and its write-ahead-log sidecars (-wal/-shm), plus the previous trace file: a stale WAL left
// sitting over a freshly created file would corrupt reads. File.Delete is a no-op when the file is absent
// (the directory was checked above).
//
// Only a previous run of this tour is replaced. An existing file at the path may be something the user cares
// about, so it is replaced only when it proves to be the tour's own database (see TourDatabase); anything else is
// refused and left alone.
if (File.Exists(dbPath) && !TourDatabase.IsTourDatabase(dbPath, out var notTheTours))
    return BadDatabasePath($"\"{dbPath}\" already exists and is not a database this tour wrote ({notTheTours}), so it is left alone. Pass a new path, or delete that file yourself.");

// A trace beside the tour's database is replaced only when it is that database's own trace: a user may have saved
// another file under the same name since the last run.
var digestPath = TourDatabase.DigestPathOf(tracePath);
if (File.Exists(dbPath) && File.Exists(tracePath) && !TourDatabase.IsTourTrace(tracePath, out var notTheTrace))
    return BadDatabasePath($"\"{tracePath}\" already exists and is not the trace this tour wrote ({notTheTrace}), so it is left alone. Pass a new path, or delete that file yourself.");

// The sidecars and the trace are the tour's only when its database beside them is: with no database at the path,
// nothing proves that a file of theirs is the tour's, so the run refuses before it deletes anything.
if (!File.Exists(dbPath)
    && new[] { dbPath + "-wal", dbPath + "-shm", tracePath, digestPath }.FirstOrDefault(File.Exists) is { } unowned)
    return BadDatabasePath($"\"{unowned}\" already exists, and with no tour database at \"{dbPath}\" nothing shows it is this tour's, so it is left alone. Pass a new path, or delete that file yourself.");
// Only the files present now, each proven the tour's above, are deleted: a file saved here after these checks is not.
var owned = new[] { tracePath, digestPath, dbPath + "-wal", dbPath + "-shm", dbPath }.Where(File.Exists).ToList();
try
{
    // The database goes last: it is what proves the other files are the tour's, so a run killed partway through this
    // loop leaves it in place and the next run can finish the reset.
    foreach (var stale in owned)
        File.Delete(stale);
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
{
    return BadDatabasePath($"The previous run's files at \"{dbPath}\" could not be removed ({ex.Message}). Close any program using them, or pass another path.");
}

var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
{
    DataSource = dbPath,
    Password = TourDatabase.Password, // production: derive from an IKeyProvider (DPAPI/Keychain/libsecret)
    Pooling = false,
});

// The tamper-evident hash chain (ADR-0017) is keyed here — the recommended posture. A keyed chain
// (HMAC-SHA256 under a key the writer holds) is tamper-evident against anyone without the key; an unkeyed
// chain (SHA-256, the default if you pass no provider) catches corruption and any edit made without
// recomputing the chain, but anyone who can edit rows can recompute it.
// UnprotectedFileKeyProvider is loudly insecure-by-name (it stores the key in a plain file) and used here
// only because this is a throwaway, cross-platform demo; production code uses DpapiKeyProvider /
// MacKeychainKeyProvider / LibsecretKeyProvider so the key lives in the OS keystore. The key lands beside
// the database in a .keys directory; the run also leaves it on disk so `metatron verify --chain-key-env`
// can re-check the chain afterward.
var keyDirectory = Path.Combine(databaseDirectory, "metatron-quickstart.keys");
var chainKeys = new UnprotectedFileKeyProvider(keyDirectory);

Console.WriteLine("================================================================");
Console.WriteLine(" Metatron: a short tour of an event-sourced store, in your process");
Console.WriteLine(" Everything below runs against a REAL encrypted SQLite file on disk.");
Console.WriteLine("================================================================");
Console.WriteLine();
Console.WriteLine("We model two bank accounts. Every change is an immutable EVENT;");
Console.WriteLine("a balance is COMPUTED by replaying the events, never kept as the truth.");
Console.WriteLine();

// SystemClock + GuidIdGenerator are Metatron.Sqlite's batteries-included IClock/IIdGenerator (ADR-0024) —
// no need to hand-write them. For replay/tests, inject Metatron.Testing's ManualClock/MonotonicIdGenerator.
// The same clock stamps the snapshot in step 4: time comes through IClock, never the wall clock directly.
var clock = new SystemClock();
var notifier = new EventNotifier();

// Teardown order: the notifier delivers on a background drainer, so a subscriber callback (here
// pump.RunToHead, which reads the store) can still be in flight at shutdown. Either of two things makes that
// safe: disposing the notifier before the store (EventNotifier.DisposeAsync drains every pending callback,
// then stops), or the store's own Dispose, which drains the notifier before it closes (ADR-0049). The tour
// uses the first: `store` is the outer using and is disposed last, after the subscription and the notifier.
using var store = new SqliteEventStore(factory, clock, new GuidIdGenerator(), notifier: notifier, chainKeyProvider: chainKeys);
await using (notifier)
{
    // 5 (wired early so it sees every append): notifier + checkpointed catch-up pump = a view that
    // updates itself. We read its caught-up position at the end, in step 5.
    var live = new BalanceProjection();
    var pump = new CatchUpPump(store, new SqliteCheckpointStore(store)); // checkpoint survives restarts (ADR-0008)
    using var subscription = notifier.Subscribe(_ => pump.RunToHead(live));

    // 1. append — payloads are opaque JSON under a stable, versioned `kind`. We capture each returned
    //    envelope only to print the real Sequence the store assigned (1-based, globally monotonic).
    Console.WriteLine("STEP 1: APPEND  (an event log only grows: we never update or delete, only append)");
    Console.WriteLine("  Recording four money movements as immutable events:");
    var movements = new[]
    {
        (env: store.Append(Deposit("acct-1", 100)), label: "deposit   +$100"),
        (env: store.Append(Deposit("acct-1", 50)), label: "deposit   +$50"),
        (env: store.Append(Deposit("acct-2", 7)), label: "deposit   +$7"),
        // optimistic concurrency (ADR-0013): acct-1's last event is seq 2, so its stream version is 2 (a
        // version is the last sequence, not a count of events). This withdrawal insists the stream is still at
        // version 2 — a second writer that slipped in first would get a ConcurrencyException.
        (env: store.Append(Withdraw("acct-1", 30), expectedStreamVersion: 2), label: "withdraw  -$30"),
    };
    foreach (var (env, label) in movements)
        Console.WriteLine($"     seq {env.Sequence}   {env.StreamId}   {label}");
    Console.WriteLine("  These four events are now the single source of truth: every balance below is derived from them.");
    Console.WriteLine();

    // 2. projection — fold the whole log into state.
    Console.WriteLine("STEP 2: STATE IS A FOLD  (a balance is computed by replaying events)");
    var balances = new BalanceProjection();
    new Replayer(store).Rebuild(balances);
    Console.WriteLine("  Replaying all four events through a tiny fold gives each account's balance:");
    Console.WriteLine($"     acct-1  =  {Money(balances.Balances["acct-1"]),-6} (100 + 50 - 30)");
    Console.WriteLine($"     acct-2  =  {Money(balances.Balances["acct-2"]),-6} (7)");
    Console.WriteLine();

    // 3. time-travel — the exact state as of sequence 2, guaranteed identical to folding events 1..2.
    Console.WriteLine("STEP 3: TIME-TRAVEL  (rebuild the EXACT state as of any past sequence)");
    Console.WriteLine("  Rebuild the accounts as they stood right after event #2, before acct-2's deposit");
    Console.WriteLine("  (event #3) and before acct-1's withdrawal (event #4):");
    var asOf2 = new Replayer(store).RebuildEphemeral(() => new BalanceProjection(), throughSequence: 2);
    Console.WriteLine($"     acct-1  =  {Money(asOf2.Balances["acct-1"]),-6} (100 + 50; the -$30 withdrawal is event #4, not yet applied)");
    Console.WriteLine("     acct-2:  has no events at or before seq 2, so it does not exist yet");
    Console.WriteLine("  The real historical state, recomputed from the log, identical every time, never an");
    Console.WriteLine("  estimate. (Final acct-1 was $120; as of seq 2 it is $150.)");
    Console.WriteLine();

    // 4. snapshot — save the fold at a watermark; restore it and replay only the tail.
    Console.WriteLine("STEP 4: SNAPSHOT  (a cache: save the fold, later replay only the events after it)");
    var snapshots = new SqliteSnapshotStore(store);
    snapshots.Save(new Snapshot
    {
        ProjectionName = balances.Name,
        ThroughSequence = store.LastSequence,
        State = balances.CaptureState(),
        CreatedAt = clock.UtcNow,
    });
    var restored = new BalanceProjection();
    new Replayer(store).RebuildFromSnapshot(restored, snapshots);
    Console.WriteLine($"  Saved a snapshot at seq {store.LastSequence}, then rebuilt a fresh view from it:");
    Console.WriteLine($"     acct-1 = {Money(restored.Balances["acct-1"])}, acct-2 = {Money(restored.Balances["acct-2"])}   (identical to step 2: a snapshot is only");
    Console.WriteLine("     a speed-up, never a second source of truth)");
    Console.WriteLine();

    // 5. ...meanwhile the live projection caught up by itself (no polling anywhere).
    // Delivery runs on the notifier's background drainer, so the pump may not have folded the last append yet.
    // Quiesce() (ADR-0049) blocks until every announced head has been delivered while the subscription is
    // still registered, so the printed position is the true caught-up one. The check makes the "caught up on
    // its own" claim self-verifying.
    notifier.Quiesce();
    if (live.Position != store.LastSequence)
        return SelfCheckFailed($"the live view did not catch up: position {live.Position}, head {store.LastSequence}.");
    Console.WriteLine("STEP 5: SELF-UPDATING VIEW  (a projection that maintains itself, no polling)");
    Console.WriteLine("  Two small pieces, wired up BEFORE the appends, kept a second balance view current on its own:");
    Console.WriteLine("    - a NOTIFIER:    fires an in-process signal the instant an event is appended (no network,");
    Console.WriteLine("                     just an in-memory callback);");
    Console.WriteLine("    - a CATCH-UP PUMP: a tiny loop that, when poked, reads only the events the view hasn't seen");
    Console.WriteLine("                     yet and folds them in, then saves its position (a \"checkpoint\") so it");
    Console.WriteLine("                     never re-reads them.");
    Console.WriteLine("  Each append woke the pump, which folded only the events it had not seen yet: no polling, no re-replaying");
    Console.WriteLine("  history. That is how a read model stays live and cheap:");
    Console.WriteLine($"     this view has caught up through seq {live.Position}  (on its own)");
    Console.WriteLine();

    // 6. trace — the byte-stable NDJSON flight-recorder line format; commit one as a golden and the
    //    replay oracle fails a test the moment replay behavior drifts (ADR-0002/ADR-0019).
    Console.WriteLine("STEP 6: FLIGHT RECORDER  (a byte-stable trace FILE you can regression-test against)");
    var written = store.ReadFrom(0);
    var traceBuffer = new MemoryStream();
    using (var traceWriter = new StreamWriter(traceBuffer, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true))
        NdjsonEventFormat.WriteAll(traceWriter, written);
    try
    {
        TourDatabase.WriteTrace(tracePath, traceBuffer.ToArray());
    }
    catch (IOException) when (File.Exists(tracePath))
    {
        return BadDatabasePath($"\"{tracePath}\" appeared while the tour ran, so it is left alone and no trace was written. Pass a new path, or delete that file yourself.");
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return BadDatabasePath($"The trace could not be written to \"{tracePath}\" ({ex.Message}).");
    }

    using var traceReader = new StreamReader(tracePath);
    var replayed = NdjsonEventFormat.ReadAll(traceReader);
    // The printed claim is checked, not assumed: every event read back from the file serializes to exactly
    // the line the original event did.
    var byteIdentical = replayed.Count == written.Count
        && written.Zip(replayed).All(pair => string.Equals(
            NdjsonEventFormat.ToLine(pair.First), NdjsonEventFormat.ToLine(pair.Second), StringComparison.Ordinal));
    if (!byteIdentical)
        return SelfCheckFailed($"the trace did not round-trip: wrote {written.Count} events, read back {replayed.Count}, and not every line matched.");
    Console.WriteLine("  Wrote every event to a human-readable NDJSON trace file (one JSON object per line), then");
    Console.WriteLine("  read it straight back to prove the round-trip is exact:");
    Console.WriteLine($"     {replayed.Count} events round-tripped, byte-identical per line");
    Console.WriteLine($"     trace file saved at: {tracePath}");
    Console.WriteLine("  Commit one such trace as a \"golden\" file and a test fails the instant replay drifts.");
}

// The database is intentionally kept (a real consumer keeps its log; here we keep it so you can look inside
// the very file this run produced). The next run starts fresh via the delete-at-start above.
Console.WriteLine();
Console.WriteLine("----------------------------------------------------------------");
Console.WriteLine("Your encrypted event log was saved here:");
Console.WriteLine($"    {dbPath}");
Console.WriteLine();
Console.WriteLine("Look inside it with the read-only inspector (run from the repo root):");
Console.WriteLine($"    dotnet run --project src/Metatron.Tool -- inspect \"{dbPath}\" --password quickstart-demo-key");
Console.WriteLine();
Console.WriteLine("\"quickstart-demo-key\" is hard-coded for this demo. For real data, keep the key out of your shell");
Console.WriteLine("history: type it at a silent prompt into an environment variable, then use --password-env:");
Console.WriteLine("    [bash]          read -rs METATRON_QUICKSTART_KEY && export METATRON_QUICKSTART_KEY");
Console.WriteLine("    [PowerShell 7]  $env:METATRON_QUICKSTART_KEY = Read-Host -MaskInput \"key\"");
Console.WriteLine($"    dotnet run --project src/Metatron.Tool -- inspect \"{dbPath}\" --password-env METATRON_QUICKSTART_KEY");
Console.WriteLine();
// The chain is keyed (HMAC-SHA256), so verifying it needs the chain key — the inspector takes it hex-encoded
// via an env var (never on the command line). The key the demo minted lives in the .keys directory above.
var chainKeyHex = Convert.ToHexString(chainKeys.GetOrCreateKey(SqliteEventStore.ChainKeyName));
Console.WriteLine("The tamper-evident chain is KEYED. Verify it (incl. the head anchor that catches tail loss):");
Console.WriteLine($"    [bash]        export METATRON_QUICKSTART_CHAIN={chainKeyHex}");
Console.WriteLine($"    [PowerShell]  $env:METATRON_QUICKSTART_CHAIN = \"{chainKeyHex}\"");
Console.WriteLine($"    dotnet run --project src/Metatron.Tool -- verify \"{dbPath}\" --password-env METATRON_QUICKSTART_KEY --chain-key-env METATRON_QUICKSTART_CHAIN");
Console.WriteLine("----------------------------------------------------------------");
return 0;

// A database path the tour cannot use: one actionable line on stderr instead of a stack trace.
static int BadDatabasePath(string problem)
{
    Console.Error.WriteLine($"QUICKSTART: {problem}");
    Console.Error.WriteLine("Usage: dotnet run --project samples/Quickstart [-- <database-file-path>]");
    return ExitBadDatabasePath;
}

// A failed self-check, reported like every numbered sample: one line on stderr and a non-zero exit.
static int SelfCheckFailed(string problem)
{
    Console.Error.WriteLine($"QUICKSTART FAILED: {problem}");
    return ExitSelfCheckFailed;
}

static EventData Deposit(string account, decimal amount) => new()
{
    StreamId = account,
    Kind = DemoKinds.Deposited,
    Payload = JsonSerializer.Serialize(new { amount }),
    SchemaVersion = 1,
};

static EventData Withdraw(string account, decimal amount) => new()
{
    StreamId = account,
    Kind = DemoKinds.Withdrawn,
    Payload = JsonSerializer.Serialize(new { amount }),
    SchemaVersion = 1,
};

// Render a decimal as a currency amount in the invariant culture (e.g. $120), so the tour reads the same
// on every machine regardless of locale.
static string Money(decimal amount) => string.Create(CultureInfo.InvariantCulture, $"${amount}");
