// Sample 04 — Time travel (replay-to-sequence).
//
// Because the log is immutable and replay is deterministic, you can reconstruct a projection's exact state
// as it stood at any past sequence — not an estimate, the real historical state. Replayer.RebuildTo folds
// events 1..N into an existing projection; RebuildEphemeral makes a throwaway one, folds to N, and hands it
// back ("fresh instance, fold to N, read, discard"). This is the foundation other consumers' versioning and
// drift features ride on (ADR-0009).
//
//   run:  dotnet run
using System.Globalization;
using Metatron;
using Metatron.Projections;
using Metatron.Samples.TimeTravel;
using Metatron.Sqlite;

var root = Directory.CreateTempSubdirectory("metatron-sample-04-").FullName;
var dbPath = Path.Combine(root, "counter.db");
try
{
    var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbPath, Pooling = false, AllowUnencryptedAtRest = true });
    using var store = new SqliteEventStore(factory, new SystemClock(), new GuidIdGenerator());

    // Append five increments. The running total after each is the prefix sum: 10, 30, 60, 100, 150.
    long[] increments = [10, 20, 30, 40, 50];
    foreach (var n in increments)
    {
        store.Append(new EventData
        {
            StreamId = "counter",
            Kind = "counter.added.v1",
            Payload = n.ToString(CultureInfo.InvariantCulture),
            SchemaVersion = 1,
        });
    }

    var replayer = new Replayer(store);

    // Prefix sums computed by hand — the oracle the rebuilds must match exactly at every N.
    long[] expectedPrefixSums = [0, 10, 30, 60, 100, 150]; // index = throughSequence (0..5)

    Console.WriteLine("Rebuilding the counter's state as of each past sequence:");
    var allExact = true;
    for (var n = 0; n <= increments.Length; n++)
    {
        #region scenario-rebuild-ephemeral
        // RebuildEphemeral: a brand-new Counter, folded with events 1..n, returned. No long-lived projection.
        var asOfN = replayer.RebuildEphemeral(() => new Counter(), throughSequence: n);
        #endregion
        var expected = expectedPrefixSums[n];
        var exact = asOfN.Total == expected && asOfN.Position == n;
        allExact &= exact;
        Console.WriteLine($"  state @ seq {n}: total = {asOfN.Total,3}  (expected {expected,3})  {(exact ? "" : "  <-- MISMATCH")}");
    }

    // Also show RebuildTo against an existing projection instance (in-place rewind), then confirm a plain
    // Rebuild() on the same instance lands at the head.
    #region scenario-rebuild-to
    var view = new Counter();
    replayer.RebuildTo(view, throughSequence: 3); // fold events 1..3 -> 10+20+30 = 60
    var rewindTotal = view.Total; // kept for the failure message: the head rebuild below overwrites view.Total
    var rewindExact = rewindTotal == 60 && view.Position == 3;
    replayer.Rebuild(view); // back to the head -> 150
    #endregion
    var headExact = view.Total == 150 && view.Position == 5;

    if (!allExact || !rewindExact || !headExact)
    {
        Console.Error.WriteLine(
            $"SAMPLE 04 FAILED: time-travel state diverged from the prefix-sum oracle " +
            $"(per-N exact={allExact}, rewind@3={rewindExact} got {rewindTotal}, head={headExact} got {view.Total}).");
        return 1;
    }

    Console.WriteLine($"OK: state@N equals fold(events 1..N) exactly, for each N of this log, and the head rebuild lands at {view.Total}.");
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}
