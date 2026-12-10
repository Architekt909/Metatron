// Sample 08 — Notifier (a self-updating view, no polling).
//
// EventNotifier is the smallest "the log advanced" signal (ADR-0015): after each durable append the store
// raises a monotonic head watermark and a background drainer hands the latest head to subscribers. Wire a
// subscriber that pumps a projection to head, and the view keeps itself current with no polling. The
// notifier is coalescing and hostile-proof: it never blocks or fails the append, and a slow/throwing
// subscriber can't crash it — so subscribers just read from their own cursor (here, a CatchUpPump).
//
// Teardown order (the second teaching point): dispose the notifier first. EventNotifier.DisposeAsync drains
// any pending delivery and stops the drainer; doing that before disposing the store guarantees no callback
// fires against a disposed store. So: drain the notifier, then dispose the store.
//
//   run:  dotnet run
using Metatron;
using Metatron.Projections;
using Metatron.Samples.Notifier;
using Metatron.Sqlite;

var root = Directory.CreateTempSubdirectory("metatron-sample-08-").FullName;
var dbPath = Path.Combine(root, "feed.db");
try
{
    var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbPath, Pooling = false, AllowUnencryptedAtRest = true });

    // The notifier is created before the store (the store takes it in its constructor) and disposed before the
    // store (see below): its lifetime must enclose every append yet end before the store it signals about.
    var notifier = new EventNotifier();
    var view = new LiveCount();
    var deliveries = 0;

    var store = new SqliteEventStore(factory, new SystemClock(), new GuidIdGenerator(), notifier: notifier);
    try
    {
        #region subscribe
        // Pump the view to head whenever the log advances. The pump reads only the new tail from its cursor
        // (a SqliteCheckpointStore in the same DB), so coalesced/duplicate signals are harmless: it simply
        // finds nothing new to fold.
        var pump = new CatchUpPump(store, new SqliteCheckpointStore(store));
        using var subscription = notifier.Subscribe(_ =>
        {
            Interlocked.Increment(ref deliveries);
            pump.RunToHead(view);
        });
        #endregion

        // Append five events. Each one wakes the drainer, which (eventually, on a background thread) invokes
        // the subscriber that catches the view up.
        for (var i = 1; i <= 5; i++)
        {
            store.Append(new EventData
            {
                StreamId = "feed",
                Kind = "demo.appended.v1",
                Payload = $$"""{"n":{{i}}}""",
                SchemaVersion = 1,
            });
        }
        Console.WriteLine($"Appended 5 events; head is now seq {store.LastSequence}.");

        // Delivery is asynchronous, so synchronize deterministically before asserting: DisposeAsync delivers
        // any pending head, runs the subscriber one last time, then stops the drainer. After it returns, the
        // view is guaranteed to have seen the final head. This is why we dispose the notifier before the store.
        await notifier.DisposeAsync();
        Console.WriteLine($"Drained the notifier ({deliveries} delivery callback(s)); the view caught up to seq {view.Position}.");
    }
    #region teardown
    finally
    {
        // The same order on every path, including an Append that throws: drain and stop the notifier, then
        // dispose the store, so no callback can touch a disposed store. On the happy path the notifier is
        // already disposed, and a second DisposeAsync is a no-op.
        await notifier.DisposeAsync();
        store.Dispose();
    }
    #endregion

    // Self-verify: the notifier delivered at least once and the view reached the head (5). We assert
    // "delivered >= 1" rather than "== 5": the notifier intentionally coalesces (delivers the latest head,
    // not every intermediate one), and the pump-to-head subscriber catches up regardless of how many signals
    // were merged — so the load-bearing invariant is "the view is current", not a delivery count.
    var ok = deliveries >= 1 && view.Position == 5;
    if (!ok)
    {
        Console.Error.WriteLine(
            $"SAMPLE 08 FAILED: expected at least one delivery and the view caught up to seq 5; " +
            $"got deliveries={deliveries}, view.Position={view.Position}.");
        return 1;
    }

    Console.WriteLine("OK: the notifier delivered and the self-updating view caught up to the head with no polling.");
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}
