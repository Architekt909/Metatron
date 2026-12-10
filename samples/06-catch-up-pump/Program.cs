// Sample 06 — Catch-up pump (resume after restart).
//
// A read model shouldn't refold the whole log every time it wakes up. CatchUpPump pages forward from a
// stored checkpoint (the highest sequence durably folded), folds each page, and persists the checkpoint
// after each page — so memory is bounded and a crash never costs more than the page in flight (ADR-0008).
// SqliteCheckpointStore keeps that cursor inside the same encrypted database, so it survives a restart.
//
// The caveat this sample teaches: the pump resumes from the projection's own Position, which must not be behind
// the checkpoint. A volatile (in-memory) projection comes back empty after a restart, so you must restore it to the
// checkpoint first (here, by rebuilding it to that sequence). Otherwise the pump refuses with an
// InvalidOperationException rather than skip the events between them. Restore, then resume folds only the
// genuinely-new tail.
//
//   run:  dotnet run
using Metatron;
using Metatron.Projections;
using Metatron.Samples.CatchUpPump;
using Metatron.Sqlite;

var root = Directory.CreateTempSubdirectory("metatron-sample-06-").FullName;
var dbPath = Path.Combine(root, "ticks.db");
var options = new SqliteDatabaseOptions { DataSource = dbPath, Pooling = false, AllowUnencryptedAtRest = true };
try
{
    long checkpointAfterFirstRun;
    int firstRunApplies;

    // --- "Process run #1": append 3 events, pump a fresh view to head, checkpoint persists. ---
    using (var store = new SqliteEventStore(new SqliteConnectionFactory(options), new SystemClock(), new GuidIdGenerator()))
    {
        AppendBatch(store, count: 3, startLabel: 1);

        var checkpoints = new SqliteCheckpointStore(store);
        var view = new Tally();
        var pump = new CatchUpPump(store, checkpoints);

        var head = pump.RunToHead(view);
        firstRunApplies = view.AppliedCount; // should be 3 — it folded the whole log once
        checkpointAfterFirstRun = checkpoints.GetPosition(view.Name);
        Console.WriteLine($"Run #1: appended 3, pumped to head seq {head}; folded {firstRunApplies} events; checkpoint = {checkpointAfterFirstRun}.");
    }

    // --- "Restart": brand-new store + brand-new (empty) view. The checkpoint is still in the DB. ---
    int resumeApplies;
    long finalPosition;
    int totalCount;
    using (var store = new SqliteEventStore(new SqliteConnectionFactory(options), new SystemClock(), new GuidIdGenerator()))
    {
        #region resume
        var checkpoints = new SqliteCheckpointStore(store);
        var resumed = new Tally();

        #region scenario-restore
        // Restore the volatile projection to the checkpoint before pumping (the caveat above). Rebuild to the
        // checkpoint sequence sets Position == checkpoint; the pump then resumes from there, not from 0.
        new Replayer(store).RebuildTo(resumed, throughSequence: checkpoints.GetPosition(resumed.Name));
        #endregion
        Console.WriteLine($"Restart: rebuilt the empty view to the checkpoint (now at seq {resumed.Position}); folded {resumed.AppliedCount} events to get there.");
        var appliesAfterRestore = resumed.AppliedCount;

        // Now append a new tail of 2 events and resume. The pump must fold only those 2.
        AppendBatch(store, count: 2, startLabel: 4);
        #region scenario-resume
        var pump = new CatchUpPump(store, checkpoints);
        finalPosition = pump.RunToHead(resumed);
        #endregion
        #endregion

        resumeApplies = resumed.AppliedCount - appliesAfterRestore; // applies attributable to the resume
        totalCount = (int)store.LastSequence;
        Console.WriteLine($"Resume: appended 2 more; the pump folded {resumeApplies} new event(s) and reached seq {finalPosition}.");
    }

    // Self-verify: run #1 folded all 3; the checkpoint persisted at 3; the resume folded only the 2 new
    // events (not the whole 5) and landed at head 5.
    var ok = firstRunApplies == 3
        && checkpointAfterFirstRun == 3
        && resumeApplies == 2
        && finalPosition == 5
        && totalCount == 5;
    if (!ok)
    {
        Console.Error.WriteLine(
            $"SAMPLE 06 FAILED: expected run1Applies=3, checkpoint=3, resumeApplies=2, final=5, total=5; " +
            $"got run1={firstRunApplies}, checkpoint={checkpointAfterFirstRun}, resume={resumeApplies}, " +
            $"final={finalPosition}, total={totalCount}.");
        return 1;
    }

    Console.WriteLine("OK: the checkpoint persisted across the restart, and the resume folded only the new tail.");
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}

// Appends `count` "demo.ticked.v1" events to a single stream; the payload is just an opaque label.
static void AppendBatch(SqliteEventStore store, int count, int startLabel)
{
    for (var i = 0; i < count; i++)
    {
        store.Append(new EventData
        {
            StreamId = "ticks",
            Kind = "demo.ticked.v1",
            Payload = $$"""{"n":{{startLabel + i}}}""",
            SchemaVersion = 1,
        });
    }
}
