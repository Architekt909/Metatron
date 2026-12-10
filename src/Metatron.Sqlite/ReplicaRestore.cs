using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

// The restore path behind SqliteEventStore.RestoreFromArchiveAsync (ADR-0029, ADR-0053): rebuild the database from the
// newest generation of a replication archive that has a base and is complete: its staged copy reaches the highest head
// a newer generation's manifest records and, when it has no manifest, the head the nearest older manifest records. The
// generation is staged beside the target under a fresh
// name, checked against its manifest, folded into one file, flushed to disk and renamed onto the target. In this file,
// that rename is the step that writes the target's name: before it the target is as it was, after it the target is the
// restore.
internal static class ReplicaRestore
{
    /// <summary>The steps <see cref="SqliteDatabaseOptions.RestoreStepForTests"/> is called with, in the order a restore reaches them.</summary>
    internal static class RestoreStep
    {
        /// <summary>The generation's base and frames are staged; nothing at the target has changed. Reached once per
        /// generation staged: a generation passed over reaches no later step.</summary>
        internal const string StageWritten = "stage-written";

        /// <summary>The staged copy met its manifest and is one closed file, its frames folded in.</summary>
        internal const string StageFolded = "stage-folded";

        /// <summary>The target's own writes are folded into its file, or it had none to fold; its sidecars are still there.</summary>
        internal const string TargetFolded = "target-folded";

        /// <summary>The target's sidecars are deleted; the staged file is not renamed yet.</summary>
        internal const string TargetCleared = "target-cleared";
    }

    // The suffix an earlier version's restore staged its files under, beside the target. A restore removes those names
    // before it stages, and never reads them.
    private const string LegacyStagingSuffix = ".partial";

    // SQLite's smallest page size (its file format, "Page Size"): the least bytes a database file can hold.
    private const int SmallestPageBytes = 512;

    internal static async Task<bool> RestoreFromArchiveAsync(SqliteDatabaseOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        // A restore overwrites the database files, so read-only options are refused first (ADR-0101).
        if (options.ReadOnly)
            throw new StoreReadOnlyException(options.DataSource);
        if (options.ReplicationSink is not { } sink)
            throw new InvalidOperationException(
                "RestoreFromArchiveAsync requires SqliteDatabaseOptions.ReplicationSink to be set (the archive to restore from).");
        if (string.IsNullOrEmpty(options.DataSource) || SqliteConnectionFactory.IsInMemory(options.DataSource))
            throw new InvalidOperationException("RestoreFromArchiveAsync requires a file-backed DataSource (not an in-memory database).");
        // The restore stages and publishes the database by name, so a `file:` URI would put it where SQLite never looks
        // (FileNamedDataSource). Refused before the archive is read or any file is written.
        FileNamedDataSource.RefuseUri(
            options.DataSource, nameof(SqliteEventStore.RestoreFromArchiveAsync), "SqliteDatabaseOptions.DataSource", nameof(options));

        var generations = await sink.ListGenerationsAsync(cancellationToken).ConfigureAwait(false);

        // Newest first. Two generations are passed over, for an older one below: one the sink returns no base for (the port
        // asks a sink to name a base only once its put completed), and one whose staged copy's AUTOINCREMENT high-water mark
        // is below its floor (CheckStage). Every other failure ends the restore: passing over a base that does not open or
        // falls short of its own manifest would come up at an older state without saying so (ADR-0053).
        //
        // The floor is monotone over the walk. provenFloor is the highest head a manifest read so far records (a newer
        // generation's, whether its base is missing or it was passed over), and every candidate must reach it: a head some
        // manifest records was durable, so no restore publishes below it. A candidate with no manifest must also reach the
        // head the nearest older manifest records. Each manifest is read from the sink at most once per restore.
        var manifests = new Dictionary<int, ReplicationManifest?>();
        long provenFloor = 0;
        for (var i = generations.Count - 1; i >= 0; i--)
        {
            var baseStream = await sink.OpenBaseAsync(generations[i], cancellationToken).ConfigureAwait(false);
            if (baseStream is null)
            {
                var unrestorable = await ReadManifestOnceAsync(sink, generations, i, manifests, cancellationToken).ConfigureAwait(false);
                provenFloor = Math.Max(provenFloor, unrestorable?.HeadSequence ?? 0);
                continue;
            }

            // The sink owns the stream's source; the restore disposes the stream (ADR-0072).
            await using (baseStream.ConfigureAwait(false))
            {
                // The manifest before the frames (RestoreGenerationAsync reads them): a pump that ships while the restore
                // reads writes the frames before the manifest that records them, so frames read after the manifest hold at
                // least what it records. The floor is read here too, so a damaged manifest refuses with nothing staged.
                var manifest = await ReadManifestOnceAsync(sink, generations, i, manifests, cancellationToken).ConfigureAwait(false);
                var floor = manifest is null
                    ? Math.Max(provenFloor, await NearestOlderManifestHeadAsync(sink, generations, i, manifests, cancellationToken).ConfigureAwait(false))
                    : provenFloor;
                if (await RestoreGenerationAsync(options, sink, generations[i], baseStream, manifest, floor, cancellationToken)
                        .ConfigureAwait(false))
                {
                    return true;
                }

                provenFloor = Math.Max(floor, manifest?.HeadSequence ?? 0);
            }
        }

        // A manifest recorded a head and no generation with a base reaches it: the archive records events no base restores,
        // so "nothing to restore" would be false.
        if (provenFloor > 0)
        {
            throw new IncompleteRestoreException(
                $"Restore found no generation with a base that reaches head sequence {provenFloor}, which a manifest in the "
                + $"archive records: the replica is incomplete or stale (a base lost, or put without the frames that complete "
                + $"it). Nothing was written to '{options.DataSource}'. Fetch a complete generation before opening; refusing "
                + "to start below a head the archive records.");
        }

        return false;
    }

    // Restores `generation` from its base, its `manifest` (null when it has none) and its frames, returns false when its
    // staged copy falls below `floor` and it is passed over, or throws with the target as it was. The steps, in order:
    // build both factories, the target's first, so options they refuse are refused before anything is written and the
    // refusal names the target; read the frames; stage; check and fold the stage, or pass it over; flush it; fold the
    // target's own writes; publish. The finally removes the staged files it can (RemoveStage) and zeroes both factories'
    // key copies.
    private static async Task<bool> RestoreGenerationAsync(
        SqliteDatabaseOptions options, IDurableReplicationSink sink, string generation, Stream baseStream, ReplicationManifest? manifest,
        long floor, CancellationToken cancellationToken)
    {
        var dataSource = options.DataSource;
        var stage = DurableFileSystem.TempSiblingPath(dataSource);
        var targetFactory = new SqliteConnectionFactory(options.ForWorkingFile(dataSource), neverCheckpointOnClose: true);
        SqliteConnectionFactory? stageFactory = null;
        try
        {
            stageFactory = new SqliteConnectionFactory(options.ForWorkingFile(stage));

            var frames = await sink.ReadFramesAsync(generation, cancellationToken).ConfigureAwait(false);

            DurableFileSystem.CreateDirectoryDurably(Path.GetDirectoryName(Path.GetFullPath(dataSource))!);
            RemoveLegacyStage(dataSource);
            await StageAsync(stage, baseStream, frames, generation, dataSource, cancellationToken).ConfigureAwait(false);
            options.RestoreStepForTests?.Invoke(RestoreStep.StageWritten);

            // From here to the publish nothing awaits and nothing reads the token, so a cancellation cannot stop the
            // restore between deleting the target's sidecars and the rename.
            if (!CheckStage(stageFactory, stage, generation, manifest, frames, floor, dataSource))
                return false;
            options.RestoreStepForTests?.Invoke(RestoreStep.StageFolded);
            FlushToDisk(stage);
            FoldTarget(targetFactory, dataSource);
            options.RestoreStepForTests?.Invoke(RestoreStep.TargetFolded);
            Publish(stage, dataSource, options.RestoreStepForTests);
            return true;
        }
        finally
        {
            RemoveStage(stage);
            stageFactory?.ZeroRawKey();
            targetFactory.ZeroRawKey();
        }
    }

    // Writes the generation's base to `stage` and its frames, when it has any, to the stage's -wal: the pair SQLite opens
    // together. Each name is new (CreateNew) and each copy runs in bounded chunks, so a full-sized base never lands in one
    // array (ADR-0072). Neither file is flushed here: FlushToDisk flushes the one file the fold leaves.
    private static async Task StageAsync(
        string stage, Stream baseStream, byte[] frames, string generation, string dataSource, CancellationToken cancellationToken)
    {
        // An empty base holds no database, and SQLite would open it as an empty one, so the generation cannot be restored.
        var baseBytes = await WriteAsync(stage, baseStream, cancellationToken).ConfigureAwait(false);
        if (baseBytes == 0)
        {
            throw new IncompleteRestoreException(
                $"Restore of generation '{generation}' found its base empty: the replica is incomplete or stale (a base whose "
                + $"write was cut off). Nothing was written to '{dataSource}'. Fetch a newer or complete generation before opening.");
        }

        // A database file holds at least one page, and no page is smaller than SmallestPageBytes. A shorter base is not a
        // database, and SQLite cannot be left to say so: its Unix file layer reports a 1-byte file as empty (os_unix.c,
        // unixFileSize), so it would open one there as a new empty database.
        if (baseBytes < SmallestPageBytes)
        {
            throw new StoreOpenException(
                StoreOpenFailure.NotADatabaseOrWrongKey,
                $"Restore of generation '{generation}' could not open its base for '{dataSource}': it holds {baseBytes} bytes, "
                + $"less than one database page, so it is not a database. Nothing was written to '{dataSource}'.",
                innerException: null);
        }

        if (frames.Length > 0)
        {
            using var framesStream = new MemoryStream(frames, writable: false);
            await WriteAsync(SqliteSidecar.WalPath(stage), framesStream, cancellationToken).ConfigureAwait(false);
        }
    }

    // Copies `content` into a new file at `path` and returns the file's length.
    private static async Task<long> WriteAsync(string path, Stream content, CancellationToken cancellationToken)
    {
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await using (stream.ConfigureAwait(false))
        {
            await content.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
            return stream.Length;
        }
    }

    // Opens the staged copy (SQLite applies its -wal while it opens), passes it over (false) when its AUTOINCREMENT
    // high-water mark is below `floor`, refuses it when that mark falls short of its manifest's head, and folds its -wal
    // into the file (true). Closing the last connection to a WAL database deletes its -wal, so after the close the copy
    // is one self-contained file; a -wal or journal that still holds writes means another connection kept it open.
    //
    // Both checks compare the high-water mark, the highest sequence the log ever assigned, not MAX(sequence): a truncation
    // lowers MAX but never the mark, so a copy whose recorded events were truncated away still reaches every head a
    // manifest recorded before the truncation, and a copy that lost commits falls below it.
    private static bool CheckStage(
        SqliteConnectionFactory stageFactory, string stage, string generation, ReplicationManifest? manifest, byte[] frames,
        long floor, string dataSource)
    {
        using (var connection = OpenStage(stageFactory, stage, generation, dataSource))
        {
            var highWater = ReadStagedHighWater(connection);
            if (highWater < floor)
                return false;

            if (manifest is not null)
            {
                if (highWater < manifest.HeadSequence)
                {
                    throw new IncompleteRestoreException(
                        $"Restore of generation '{generation}' reached head sequence {highWater} but its manifest expects head "
                        + $"{manifest.HeadSequence}: the replica is incomplete or stale (likely a base restored without all its "
                        + $"WAL frames). Nothing was written to '{dataSource}'. Fetch a newer or complete generation before "
                        + "opening; refusing to start at a silently truncated state.");
                }
            }

            var (folded, walFrames) = SqliteEventStore.CheckpointTruncateCounted(connection);
            if (manifest?.CommittedWalBytes is { } committed)
                CheckFrames(generation, committed, frames, walFrames, ReadPageSize(connection), dataSource);

            if (!folded)
                throw StageNotFolded(stage, generation, dataSource);
        }

        if (DatabaseFileLocation.SidecarHoldingWrites(stage) is not null)
            throw StageNotFolded(stage, generation, dataSource);
        return true;
    }

    // The head the nearest generation older than generations[index] that has a manifest records, or 0 when none has: the
    // floor a generation without a manifest must reach. A damaged manifest throws the sink's InvalidDataException, as it
    // does for the generation being restored: it never reads as "no floor".
    private static async Task<long> NearestOlderManifestHeadAsync(
        IDurableReplicationSink sink, IReadOnlyList<string> generations, int index, Dictionary<int, ReplicationManifest?> manifests,
        CancellationToken cancellationToken)
    {
        for (var i = index - 1; i >= 0; i--)
        {
            if (await ReadManifestOnceAsync(sink, generations, i, manifests, cancellationToken).ConfigureAwait(false) is { } manifest)
                return manifest.HeadSequence;
        }

        return 0;
    }

    // generations[index]'s manifest, read from the sink the first time a restore asks and from `manifests` (by index)
    // after that, so one restore reads each manifest at most once.
    private static async Task<ReplicationManifest?> ReadManifestOnceAsync(
        IDurableReplicationSink sink, IReadOnlyList<string> generations, int index, Dictionary<int, ReplicationManifest?> manifests,
        CancellationToken cancellationToken)
    {
        if (!manifests.TryGetValue(index, out var manifest))
        {
            manifest = await sink.ReadManifestAsync(generations[index], cancellationToken).ConfigureAwait(false);
            manifests[index] = manifest;
        }

        return manifest;
    }

    // The frame checks of a manifest that records the bytes shipped (ReplicationManifest.CommittedWalBytes). A frame lost
    // or damaged ends SQLite's WAL recovery at the commit before it, even when the frames it cost held no event (a
    // truncation's, for example), and the head check cannot see that. Three refusals, in order:
    // - the recorded figure is one no log of this page size has (neither 0 nor a header and whole frames): the manifest is
    //   damaged;
    // - the frames hold fewer bytes than the manifest records: frames were lost;
    // - SQLite applied fewer bytes than the frames' last commit spans (WalCommitScan): a frame before that commit is
    //   damaged. The scan counts commits, not bytes, so frames a rolled-back transaction left after the last commit (commit
    //   size 0) ask for nothing.
    // Residual: an OnConnectionOpened hook that writes on the staged copy adds its frames to what SQLite applied, and one
    // that checkpoints it leaves none counted; the hook's documentation forbids both (SqliteDatabaseOptions).
    private static void CheckFrames(string generation, long committed, byte[] frames, long walFrames, long pageSize, string dataSource)
    {
        var frameBytes = WalCommitScan.FrameHeaderBytes + pageSize;
        if (committed != 0 && (committed < WalCommitScan.HeaderBytes + frameBytes || (committed - WalCommitScan.HeaderBytes) % frameBytes != 0))
        {
            throw new InvalidDataException(
                $"Restore of generation '{generation}' found its manifest damaged: it records {committed} write-ahead log bytes, "
                + $"which no log of {pageSize}-byte pages can hold. Nothing was written to '{dataSource}'. Fetch a complete "
                + "generation before opening.");
        }

        if (frames.Length < committed)
        {
            throw new IncompleteRestoreException(
                $"Restore of generation '{generation}' holds {frames.Length} bytes of its write-ahead log but its manifest "
                + $"records {committed}: the replica is incomplete or stale (frames were lost). Nothing was written to "
                + $"'{dataSource}'. Fetch a newer or complete generation before opening; refusing to start at a silently "
                + "truncated state.");
        }

        var applied = walFrames > 0 ? WalCommitScan.HeaderBytes + (walFrames * frameBytes) : 0;
        var lastCommitEnd = WalCommitScan.LastCommitEnd(frames);
        if (lastCommitEnd is null || applied < lastCommitEnd)
        {
            var held = lastCommitEnd is { } end ? $"its frames hold commits through byte {end}" : "its header is damaged";
            throw new IncompleteRestoreException(
                $"Restore of generation '{generation}' applied {applied} bytes of its write-ahead log but {held}: the replica "
                + $"is incomplete or stale (frames were damaged). Nothing was written to '{dataSource}'. Fetch a newer or "
                + "complete generation before opening; refusing to start at a silently truncated state.");
        }
    }

    // The factory's own open, with a refusal (a wrong key, a file that is not a database, options it cannot open with)
    // restated for the restore: which generation, which target, and that the target was not touched. The factory's own
    // message names the staged copy's temporary path, which is replaced by the base's name.
    private static SqliteConnection OpenStage(SqliteConnectionFactory stageFactory, string stage, string generation, string dataSource)
    {
        try
        {
            return stageFactory.Open();
        }
        catch (StoreOpenException refused)
        {
            throw new StoreOpenException(
                refused.Failure,
                refused.FileAccessCause,
                $"Restore of generation '{generation}' could not open its base for '{dataSource}': "
                + $"{refused.Message.Replace(stage, $"the base of generation '{generation}'", StringComparison.Ordinal)} "
                + $"Nothing was written to '{dataSource}'.",
                refused);
        }
    }

    private static InvalidOperationException StageNotFolded(string stage, string generation, string dataSource) =>
        new($"Restore of generation '{generation}' could not fold its replicated frames into one file, because another "
            + $"connection was reading the restored copy '{stage}'. Nothing was written to '{dataSource}'. Close any connection "
            + $"your OnConnectionOpened hook keeps open, delete '{stage}' and its -wal and -shm files if they are still there, "
            + "then restore again.");

    // The staged copy's AUTOINCREMENT high-water mark over its base and recovered -wal (SqliteEventStore.
    // ReadSequenceHighWater): the one reading every manifest-head comparison uses. sqlite_sequence and the sequence column
    // are plaintext (only payloads are encrypted), so this reads under page-level encryption with the caller's key.
    private static long ReadStagedHighWater(SqliteConnection connection)
    {
        // A base whose events table lived only in frames that were rejected (tampered) or never present has no events
        // table at all: that is an empty restore at 0, not a failure to read, so the read is guarded rather than letting
        // a "no such table" SqliteException out.
        using (var exists = connection.CreateCommand())
        {
            // One row when the events table exists, none when it does not.
            exists.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'events';";
            if (exists.ExecuteScalar() is null)
                return 0;
        }

        return SqliteEventStore.ReadSequenceHighWater(connection, transaction: null);
    }

    // PRAGMA page_size: the bytes of one database page, which is also the page each WAL frame carries.
    private static long ReadPageSize(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA main.page_size;";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // The fold ran at the caller's synchronous level, which may be Off; this flush puts every page of the staged file on
    // stable storage before the rename publishes it. Flush(flushToDisk: true) issues FlushFileBuffers (Windows) / fsync
    // (Unix), and needs a handle open for writing.
    private static void FlushToDisk(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
        stream.Flush(flushToDisk: true);
    }

    // A target whose file holds bytes and whose -wal or journal holds writes: those writes are folded into its file before
    // Publish deletes the sidecars, so a process that dies between that delete and the rename leaves the target with every
    // write it held. Beside an absent or empty file there is nothing to fold, and nothing is opened: an open there would
    // create an empty database at the target and drop the -wal.
    private static void FoldTarget(SqliteConnectionFactory targetFactory, string dataSource)
    {
        if (new FileInfo(dataSource) is not { Exists: true, Length: > 0 }
            || DatabaseFileLocation.SidecarHoldingWrites(dataSource) is not { } sidecar)
        {
            return;
        }

        using (var connection = OpenTarget(targetFactory, sidecar, dataSource))
        {
            // Two PRAGMAs on this connection only, whatever the caller set, so the fold never truncates the -wal before the
            // pages it copied are on disk. synchronous=FULL: SQLite syncs the database file after a checkpoint copies the
            // -wal's pages into it and before it truncates the -wal; at Off it skips that sync, and a power loss after the
            // truncation could lose writes the old -wal alone held durably. checkpoint_fullfsync=ON: on macOS that sync is
            // F_FULLFSYNC, which reaches the drive's media, even when the caller turned FullFsync off; elsewhere it does
            // nothing. Both return no rows.
            using (var durable = connection.CreateCommand())
            {
                durable.CommandText = "PRAGMA main.synchronous=FULL; PRAGMA checkpoint_fullfsync=ON;";
                durable.ExecuteNonQuery();
            }

            if (!SqliteEventStore.CheckpointTruncate(connection))
                throw TargetNotFolded(sidecar, dataSource, "another connection was reading it", innerException: null);
        }

        if (DatabaseFileLocation.SidecarHoldingWrites(dataSource) is { } left)
            throw TargetNotFolded(left, dataSource, "the file still holds writes after the fold", innerException: null);
    }

    private static SqliteConnection OpenTarget(SqliteConnectionFactory targetFactory, string sidecar, string dataSource)
    {
        try
        {
            return targetFactory.Open();
        }
        catch (Exception refused) when (refused is StoreOpenException or SqliteException)
        {
            throw TargetNotFolded(sidecar, dataSource, $"it did not open: {refused.Message}", refused);
        }
    }

    private static InvalidOperationException TargetNotFolded(string sidecar, string dataSource, string reason, Exception? innerException) =>
        new($"RestoreFromArchiveAsync found writes in '{sidecar}' that it could not fold into '{dataSource}' ({reason}). The "
            + $"target still holds every write it held. Move '{dataSource}' and its -wal, -shm and -journal files aside, or "
            + "delete them if those writes are not needed, then restore again.",
            innerException);

    // The publish, with no await and no token. The target's sidecars go first, and their deletes are made durable before
    // the rename: SQLite applies a -wal to whatever file sits beside it, so the restored file must never meet the old
    // target's. The rename then writes the target's name (written through to disk on Windows, ReplaceDurably), and the
    // folder sync after it makes the new entry durable on POSIX.
    private static void Publish(string stage, string dataSource, Action<string>? step)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(dataSource))!;
        File.Delete(SqliteSidecar.WalPath(dataSource));
        File.Delete(SqliteSidecar.SharedMemoryPath(dataSource));
        File.Delete(SqliteSidecar.RollbackJournalPath(dataSource));
        DurableFileSystem.SyncDirectoryEntry(folder);
        step?.Invoke(RestoreStep.TargetCleared);
        DurableFileSystem.ReplaceDurably(stage, dataSource);
        DurableFileSystem.SyncDirectoryEntry(folder);
    }

    // Every file a restore stages: the stage and the sidecars SQLite made beside it. Best effort, as a cleanup that runs
    // after a failure must not hide it. On Windows a file another connection still holds open stays; StageNotFolded names
    // it for the case where a hook's connection holds it.
    private static void RemoveStage(string stage)
    {
        FileCleanup.TryDelete(stage);
        FileCleanup.TryDelete(SqliteSidecar.WalPath(stage));
        FileCleanup.TryDelete(SqliteSidecar.SharedMemoryPath(stage));
        FileCleanup.TryDelete(SqliteSidecar.RollbackJournalPath(stage));
    }

    // The fixed names an earlier version's restore staged under, which its crash could leave beside the target.
    private static void RemoveLegacyStage(string dataSource)
    {
        FileCleanup.TryDelete(dataSource + LegacyStagingSuffix);
        FileCleanup.TryDelete(SqliteSidecar.WalPath(dataSource) + LegacyStagingSuffix);
    }
}
