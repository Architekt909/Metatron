// Sample 15 — Maintenance ("archive then drop", keeping the log bounded).
//
// An append-only log grows forever unless you bound it — on purpose, behind the guarded maintenance door
// (ADR-0007), never the everyday append/read surface. The safe recipe this sample runs end to end:
//   1. Snapshot a projection at a watermark (so the prefix below it is reconstructable);
//   2. Archive the prefix to a portable NDJSON+zstd segment beside the DB (box it up before dropping it);
//   3. Truncate below the watermark — refused unless a stored snapshot of each named projection covers the dropped
//      prefix (the store reads the snapshot rows; it does not take the caller's word for it);
//   4. Reclaim the freed pages back to the OS.
// Then it proves the two things that make truncation safe rather than lossy:
//   - replay still reconstructs the exact state, resuming from the snapshot across the truncated gap;
//   - the archived prefix is still readable via SegmentArchive.Read (history isn't lost, just relocated).
//
// This runs on an unencrypted store so the archive (plaintext by design) needs no extra protection; we still
// pass allowPlaintextExport: true to show the call shape (it's a no-op without payload encryption).
//
//   run:  dotnet run
using Metatron;
using Metatron.Projections;
using Metatron.Samples.Maintenance;
using Metatron.Snapshots;
using Metatron.Sqlite;

var root = Directory.CreateTempSubdirectory("metatron-sample-15-").FullName;
var dbPath = Path.Combine(root, "meter.db");
try
{
    var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbPath, Pooling = false, AllowUnencryptedAtRest = true });
    // Time comes through one IClock, never the wall clock directly: the store stamps events with it, and the
    // snapshot below reads it too.
    var clock = new SystemClock();
    using var store = new SqliteEventStore(factory, clock, new GuidIdGenerator());

    // Eight increments; the full total is 1+2+...+8 = 36 at head seq 8.
    for (var i = 1; i <= 8; i++)
    {
        store.Append(new EventData
        {
            StreamId = "meter",
            Kind = "meter.ticked.v1",
            Payload = i.ToString(System.Globalization.CultureInfo.InvariantCulture),
            SchemaVersion = 1,
        });
    }

    var replayer = new Replayer(store);
    var snapshots = new SqliteSnapshotStore(store);

    // Ground truth before any maintenance: a full fold over all 8 events.
    var truthBefore = new RunningSum();
    replayer.Rebuild(truthBefore);
    Console.WriteLine($"Before maintenance: head seq {truthBefore.Position}, total {truthBefore.Total}.");

    #region scenario-bound-the-log
    // 1. Snapshot at sequence 5 (covers the prefix 1..5 we intend to drop).
    const long watermark = 5;
    var atWatermark = new RunningSum();
    replayer.RebuildTo(atWatermark, throughSequence: watermark);
    snapshots.Save(new Snapshot
    {
        ProjectionName = atWatermark.Name,
        ThroughSequence = atWatermark.Position,
        State = atWatermark.CaptureState(),
        CreatedAt = clock.UtcNow,
    });
    Console.WriteLine($"Snapshotted '{atWatermark.Name}' at seq {watermark} (total {atWatermark.Total}).");

    // 2. Archive the prefix [1..5] to a segment file beside the DB, before dropping it.
    var archive = store.Maintenance.ArchiveSegment(fromSequence: 1, toSequence: watermark, allowPlaintextExport: true);
    Console.WriteLine($"Archived events {archive.FromSequence}..{archive.ToSequence} ({archive.EventCount} events, {archive.FileBytes:N0} bytes) -> {archive.Path}");

    // 3. Truncate below 6 (drop 1..5). The store first reads the snapshot rows: the projection named here must have a
    // snapshot covering through at least keepFrom - 1 = 5, or nothing is deleted. The snapshot saved in step 1 does.
    var removed = store.Maintenance.TruncateBelow(keepFromSequence: watermark + 1, coveredProjections: [atWatermark.Name]);
    Console.WriteLine($"Truncated below seq {watermark + 1}: removed {removed} events.");

    // 4. Reclaim the freed pages back to the OS (VACUUM + WAL checkpoint).
    store.Maintenance.Reclaim();
    #endregion
    var stats = store.Maintenance.GetStorageStats();
    Console.WriteLine($"After reclaim: {stats.EventCount} events retained, lowest seq {stats.LowestSequence}, highest {stats.HighestSequence}, db {stats.DatabaseFileBytes:N0} bytes.");

    // Prove replay-via-snapshot still reaches the exact pre-truncation state: the prefix is gone, so this
    // only works because the snapshot bridges the gap (RebuildTo resumes from it, then folds the tail 6..8).
    #region scenario-replay-across-gap
    var afterTruncate = new RunningSum();
    replayer.RebuildTo(afterTruncate, throughSequence: 8, snapshots);
    Console.WriteLine($"Replay-via-snapshot to head: total {afterTruncate.Total} (head seq {afterTruncate.Position}).");

    // Prove the archived prefix is still readable.
    var archived = SegmentArchive.Read(archive.Path);
    #endregion
    var archivedSum = archived.Sum(e => long.Parse(e.Payload, System.Globalization.CultureInfo.InvariantCulture));
    Console.WriteLine($"Read the archive back: {archived.Count} events summing to {archivedSum}.");

    // Self-verify the three invariants: truncation kept the log consistent (5 removed, 3 retained, lowest
    // seq now 6); replay-via-snapshot is exact (matches the pre-truncation total 36 at head 8); and the
    // archive is re-readable (5 events, prefix sum 1..5 = 15).
    var ok = removed == 5
        && stats.EventCount == 3
        && stats.LowestSequence == 6
        && stats.HighestSequence == 8
        && afterTruncate.Total == truthBefore.Total
        && afterTruncate.Total == 36
        && afterTruncate.Position == 8
        && archived.Count == 5
        && archivedSum == 15;
    if (!ok)
    {
        Console.Error.WriteLine(
            $"SAMPLE 15 FAILED: removed={removed}, retained={stats.EventCount}, lowest={stats.LowestSequence}, " +
            $"highest={stats.HighestSequence}, replayTotal={afterTruncate.Total} (want {truthBefore.Total}), " +
            $"replayPos={afterTruncate.Position}, archived={archived.Count}, archivedSum={archivedSum}.");
        return 1;
    }

    Console.WriteLine("OK: truncate kept the log consistent, replay-via-snapshot is exact, and the archive is re-readable.");
    return 0;
}
finally
{
    // The cold-archive segment is written beside the database, so deleting the directory removes it too.
    Directory.Delete(root, recursive: true);
}
