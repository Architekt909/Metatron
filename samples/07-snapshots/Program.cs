// Sample 07 — Snapshots (accelerated rebuilds).
//
// Replaying a long log from sequence 0 every time is wasteful. A snapshot captures a projection's state at a
// watermark; a later rebuild restores that state and folds only the events after it (ADR-0007). The result
// is provably identical to a full fold — a snapshot is a speed-up, never a second source of truth. (It is
// also what lets a log be truncated below the watermark and still be reconstructable — see rung 15.)
//
//   run:  dotnet run
using Metatron;
using Metatron.Projections;
using Metatron.Samples.Snapshots;
using Metatron.Snapshots;
using Metatron.Sqlite;

var root = Directory.CreateTempSubdirectory("metatron-sample-07-").FullName;
var dbPath = Path.Combine(root, "counter.db");
try
{
    var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbPath, Pooling = false, AllowUnencryptedAtRest = true });
    // Time comes through one IClock, never the wall clock directly: the store stamps events with it, and the
    // snapshot below reads it too.
    var clock = new SystemClock();
    using var store = new SqliteEventStore(factory, clock, new GuidIdGenerator());

    // Six increments; the prefix sums are 5, 15, 30, 50, 75, 105.
    long[] increments = [5, 10, 15, 20, 25, 30];
    foreach (var n in increments)
    {
        store.Append(new EventData
        {
            StreamId = "counter",
            Kind = "counter.added.v1",
            Payload = n.ToString(System.Globalization.CultureInfo.InvariantCulture),
            SchemaVersion = 1,
        });
    }

    var replayer = new Replayer(store);
    var snapshots = new SqliteSnapshotStore(store);

    // The ground truth: a full fold from sequence 0 over all six events.
    var full = new SnapshotableCounter();
    replayer.Rebuild(full);
    Console.WriteLine($"Full fold over {full.AppliedCount} events: total = {full.Total} (head seq {full.Position}).");

    #region snapshot
    // Take a snapshot at sequence 4 (after the first four events: total 5+10+15+20 = 50). We rebuild a fresh
    // projection TO sequence 4, capture its opaque state, and save it keyed by (name, watermark).
    #region scenario-save-snapshot
    var atFour = new SnapshotableCounter();
    replayer.RebuildTo(atFour, throughSequence: 4);
    snapshots.Save(new Snapshot
    {
        ProjectionName = atFour.Name,
        ThroughSequence = atFour.Position,
        State = atFour.CaptureState(),
        CreatedAt = clock.UtcNow, // a snapshot records when it was taken; opaque to replay
    });
    #endregion
    Console.WriteLine($"Saved a snapshot at seq {atFour.Position} (state total = {atFour.Total}).");

    // Snapshot-accelerated rebuild: a fresh instance resumes from the snapshot and folds only the tail
    // (events 5..6). RebuildFromSnapshot picks the newest usable snapshot automatically.
    #region scenario-load-snapshot
    var accelerated = new SnapshotableCounter();
    replayer.RebuildFromSnapshot(accelerated, snapshots);
    #endregion
    #endregion
    Console.WriteLine($"Snapshot-accelerated rebuild folded only {accelerated.AppliedCount} tail event(s): total = {accelerated.Total} (head seq {accelerated.Position}).");

    // Self-verify: the accelerated state equals the full-fold state, it reached the same head, and it folded
    // strictly fewer events than the full fold (proving the snapshot actually skipped the prefix).
    var ok = accelerated.Total == full.Total
        && accelerated.Position == full.Position
        && full.Total == 105
        && accelerated.AppliedCount == 2
        && accelerated.AppliedCount < full.AppliedCount;
    if (!ok)
    {
        Console.Error.WriteLine(
            $"SAMPLE 07 FAILED: expected accelerated==full (total 105, head 6) folding only the 2-event tail; " +
            $"got acceleratedTotal={accelerated.Total}, fullTotal={full.Total}, acceleratedPos={accelerated.Position}, " +
            $"fullPos={full.Position}, tailApplies={accelerated.AppliedCount}, fullApplies={full.AppliedCount}.");
        return 1;
    }

    Console.WriteLine("OK: the snapshot-accelerated state equals the full fold, reached by folding only the tail.");
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}
