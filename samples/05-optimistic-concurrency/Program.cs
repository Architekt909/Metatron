// Sample 05 — Optimistic concurrency.
//
// A stream's version is the global Sequence of its last event, not a count of events, which would break
// across interleaved streams and after truncation (ADR-0033). If a truncation removes every event of a
// stream, its version stays the Sequence of the last one removed (ADR-0120).
// Append(data, expectedStreamVersion) commits only if the stream is still at the version you read — an
// atomic check-and-append (ADR-0013). If another writer slipped in first, you get a ConcurrencyException
// carrying both the expected and the actual version, and nothing is written. The fix is the classic
// optimistic loop: reload the current version, rebuild your decision on fresh state, and retry. Metatron
// deliberately ships no automatic retry: the policy is yours.
//
//   run:  dotnet run
using Metatron;
using Metatron.Sqlite;

var root = Directory.CreateTempSubdirectory("metatron-sample-05-").FullName;
var dbPath = Path.Combine(root, "carts.db");
try
{
    var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbPath, Pooling = false, AllowUnencryptedAtRest = true });
    using var store = new SqliteEventStore(factory, new SystemClock(), new GuidIdGenerator());

    const string stream = "cart-42";

    #region conflict
    // Two actors both read the cart at version 0 and intend to append. (In real life they'd be on different
    // threads/processes; we interleave them by hand so the race is deterministic and easy to follow.)
    var versionSeenByA = store.StreamVersion(stream); // 0
    var versionSeenByB = store.StreamVersion(stream); // 0: B read before A committed

    // Actor A wins the race: the stream really is at version 0, so the append commits and it becomes version 1.
    var first = store.Append(Item(stream, "add apples"), expectedStreamVersion: versionSeenByA);
    Console.WriteLine($"Actor A appended at expected version {versionSeenByA} -> committed as seq {first.Sequence} (stream now v{store.StreamVersion(stream)}).");

    // Actor B now tries with its stale expectation of version 0, but the stream advanced to 1. This must
    // throw ConcurrencyException and write nothing.
    var conflictDetected = false;
    long observedActual = -1;
    try
    {
        store.Append(Item(stream, "add bananas"), expectedStreamVersion: versionSeenByB);
    }
    catch (ConcurrencyException ex)
    {
        conflictDetected = true;
        observedActual = ex.ActualStreamVersion;
        Console.WriteLine($"Actor B's stale append was rejected: {ex.Message}");
    }
    #endregion

    #region retry
    // The retry: reload the current version and append against it. This is the whole optimistic-concurrency
    // recipe: on conflict, refresh and try again.
    var freshVersion = store.StreamVersion(stream);
    var retried = store.Append(Item(stream, "add bananas"), expectedStreamVersion: freshVersion);
    Console.WriteLine($"Actor B reloaded version {freshVersion} and retried -> committed as seq {retried.Sequence} (stream now v{store.StreamVersion(stream)}).");
    #endregion

    // Self-verify: the conflict fired with the right actual version, the stream ended at exactly 2 events,
    // and both intended items are present in order (the winner first, the retried second).
    var events = store.ReadStream(stream);
    var payloads = events.Select(e => e.Payload).ToArray();
    var ok = conflictDetected
        && observedActual == 1
        && store.StreamVersion(stream) == 2
        && events.Count == 2
        && payloads[0].Contains("apples", StringComparison.Ordinal)
        && payloads[1].Contains("bananas", StringComparison.Ordinal);
    if (!ok)
    {
        Console.Error.WriteLine(
            $"SAMPLE 05 FAILED: expected a conflict (actual=1) then a clean retry to v2 with [apples, bananas]; " +
            $"got conflict={conflictDetected}, actual={observedActual}, version={store.StreamVersion(stream)}, " +
            $"payloads=[{string.Join(", ", payloads)}].");
        return 1;
    }

    Console.WriteLine("OK: the stale append threw ConcurrencyException; reload + retry landed cleanly.");
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}

static EventData Item(string cart, string action) => new()
{
    StreamId = cart,
    Kind = "cart.item.added.v1",
    Payload = $$"""{"action":"{{action}}"}""",
    SchemaVersion = 1,
};
