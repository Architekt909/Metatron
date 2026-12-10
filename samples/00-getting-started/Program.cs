// Sample 00: Getting started. The first program, the one the Getting started guide builds.
//
// One bank account, kept as events in an encrypted database file. The program gets its keys from a key provider,
// opens an encrypted store, appends three events, folds them into a balance (now, and as it was after the first
// event), closes the store, then opens the file again and reads the events back. Last, it checks that an event of a
// kind the projection does not know leaves the balance alone. Every adopter wires these same
// parts: a key provider, a connection factory, a store, and a projection.
//
//   run:  dotnet run
using Metatron;
using Metatron.Projections;
using Metatron.Samples.GettingStarted;
using Metatron.Sqlite;

var root = Directory.CreateTempSubdirectory("metatron-sample-00-").FullName;
var databasePath = Path.Combine(root, "ledger.db");
var keyDirectory = Path.Combine(root, "keys");

// A real app reads its key posture from its own setting and leaves it null on a machine with a key store, so that
// Select picks the operating system's key store. This sample always asks for the unprotected posture: it then runs
// on any machine, a build server included, and leaves nothing in your key store, because its keys are plain files
// in its temporary folder.
string? posture = KeyProviderSelector.UnprotectedPosture;

try
{
    #region keys
    var keys = KeyProviderSelector.Select(new KeyProviderSelectorOptions
    {
        KeyDirectory = keyDirectory,              // Windows: where the DPAPI-protected key files go
        MacKeychainService = "Ledger",            // macOS: the Keychain service that holds this app's keys
        LinuxSecretSchema = "org.example.ledger", // Linux: the Secret Service schema that holds this app's keys
        Posture = posture,                        // null: the OS key store; "unprotected": plain files
    });
    using var keyStoreHandle = keys as IDisposable; // the Linux provider holds a native handle; the others are not IDisposable
    #endregion

    #region open
    // A raw-key factory zeroes its copy of the key when its store closes, so every open builds a new factory.
    SqliteEventStore OpenStore() => new(
        new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = databasePath,
            RawKey = keys.GetOrCreateKey("ledger-db"), // 32 random bytes, created on the first run, the same ever after
        }),
        new SystemClock(),
        new GuidIdGenerator(),
        chainKeyProvider: keys); // keys the tamper-evident hash chain with a second key, "metatron-chain"
    #endregion

    decimal balanceNow;
    decimal balanceThen;
    using (var store = OpenStore())
    {
        #region append
        var first = store.Append(new EventData
        {
            StreamId = "acct-1",
            Kind = LedgerKinds.Deposited,
            Payload = """{"amount":100}""",
            SchemaVersion = 1,
        });
        store.Append(new EventData { StreamId = "acct-1", Kind = LedgerKinds.Deposited, Payload = """{"amount":50}""", SchemaVersion = 1 });
        store.Append(new EventData { StreamId = "acct-1", Kind = LedgerKinds.Withdrawn, Payload = """{"amount":30}""", SchemaVersion = 1 });
        #endregion

        #region fold
        var replayer = new Replayer(store);

        var now = new BalanceProjection();
        replayer.Rebuild(now); // empty the projection, then fold every event in the log into it
        Console.WriteLine($"acct-1 now: {now.BalanceOf("acct-1")}");

        var then = replayer.RebuildEphemeral(() => new BalanceProjection(), throughSequence: first.Sequence);
        Console.WriteLine($"acct-1 after event {first.Sequence}: {then.BalanceOf("acct-1")}");
        #endregion

        balanceNow = now.BalanceOf("acct-1");
        balanceThen = then.BalanceOf("acct-1");
    } // the store closes here: it flushes, releases the file, and zeroes its copies of the keys

    #region read
    IReadOnlyList<EventEnvelope> events;
    using (var store = OpenStore())
    {
        events = store.ReadStream("acct-1");
        foreach (var stored in events)
        {
            Console.WriteLine($"#{stored.Sequence} {stored.OccurredAt:u} {stored.Kind} {stored.Payload}");
        }
    }
    #endregion

    // An event of a kind the projection does not know, with a payload that has no "amount". The fold must leave the
    // balance alone and still move its position past the event.
    decimal balanceAfterOtherKind;
    long positionAfterOtherKind;
    long otherKindSequence;
    using (var store = OpenStore())
    {
        otherKindSequence = store.Append(new EventData
        {
            StreamId = "acct-1",
            Kind = "ledger.renamed.v1",
            Payload = """{"name":"Savings"}""",
            SchemaVersion = 1,
        }).Sequence;
        var afterOtherKind = new BalanceProjection();
        new Replayer(store).Rebuild(afterOtherKind);
        balanceAfterOtherKind = afterOtherKind.BalanceOf("acct-1");
        positionAfterOtherKind = afterOtherKind.Position;
    }

    // Self-verify: the fold gives 100 + 50 - 30 = 120 now and 100 after the first event, a second open of the
    // encrypted file under the same keys reads the three events back in order, and an event of an unknown kind changes
    // no balance but still moves the position.
    var sequences = events.Select(e => e.Sequence).ToArray();
    if (balanceNow != 120m || balanceThen != 100m || !sequences.SequenceEqual([1L, 2L, 3L])
        || balanceAfterOtherKind != 120m || positionAfterOtherKind != otherKindSequence)
    {
        Console.Error.WriteLine(
            $"SAMPLE 00 FAILED: expected a balance of 120 now and 100 after event 1, events 1,2,3 after the reopen, and a " +
            $"balance of 120 at position {otherKindSequence} after an event of an unknown kind; got now={balanceNow}, " +
            $"then={balanceThen}, events=[{string.Join(",", sequences)}], afterOtherKind={balanceAfterOtherKind} at " +
            $"position {positionAfterOtherKind}.");
        return 1;
    }

    Console.WriteLine("OK: the encrypted log folded to the right balances and read back in order after a reopen.");
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}
