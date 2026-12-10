using System.Globalization;
using System.Text;
using Metatron.Maintenance;
using Metatron.Trace;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

/// <summary>
/// The SQLite implementation of the guarded maintenance "door" (<see cref="ICompactionMaintenance"/>,
/// Metatron ADR-0007). These operations deliberately relax strict append-only immutability — in-place
/// payload rewrite, physical truncation, space reclaim — so they are reachable only via
/// <see cref="SqliteEventStore.Maintenance"/>, never the everyday append/read ports. Thread-safe
/// (ADR-0012): mutations serialize through the owning store's writer gate alongside appends;
/// introspection reads run on per-operation read connections.
/// </summary>
internal sealed class SqliteMaintenance(SqliteEventStore store) : ICompactionMaintenance
{
    private readonly SqliteEventStore _store = store;

    /// <inheritdoc/>
    public void RewritePayload(long sequence, string newPayload)
    {
        _store.ThrowIfReadOnly();
        ArgumentNullException.ThrowIfNull(newPayload);

        var rewritten = _store.ExecuteWrite(connection =>
        {
            // Mutation + chain re-anchor commit as ONE unit (ADR-0017): the rewrite changes stored bytes,
            // so every chain hash from this row to the head is recomputed in the same transaction —
            // a crash can never leave a sanctioned rewrite looking like tampering. IMMEDIATE (deferred:false),
            // like the append path: this read-then-rewrite must hold the write lock from BEGIN so a concurrent
            // writer can't commit under its read snapshot and abort the chain rewrite (see RechainLog for why).
            using var transaction = connection.BeginTransaction(deferred: false);

            // The row's stream and label decide the encryption scope (ADR-0018, ADR-0103): re-encode exactly
            // like a fresh append — compress, then encrypt under the scope's key (plaintext when the scope was
            // shredded: rewriting forgotten ciphertext to a redaction marker IS the hard-delete
            // companion). id / sequence / occurred_at / kind / schema_version stay untouched — the
            // event keeps its identity and position; only its opaque content changes.
            (PayloadKeyScope Scope, long Codec)? row;
            using (var who = connection.CreateCommand())
            {
                who.Transaction = transaction;
                // One row at most: the row's stream, and the stored payload and codec that hold its label when it has one.
                who.CommandText = "SELECT stream_id, payload, payload_codec FROM events WHERE sequence = $seq;";
                who.Parameters.AddWithValue("$seq", sequence);
                using var reader = who.ExecuteReader();
                row = reader.Read()
                    ? (SqliteEventStore.RowKeyScope(reader.GetString(0), reader.GetValue(1), reader.GetInt64(2), sequence), reader.GetInt64(2))
                    : null;
            }

            if (row is not { Scope: var rowScope, Codec: var storedCodec })
                return 0;

            // The configuration test reads the committed head before the first write. After the encoder's refusals, the
            // stored links from this row to the head are verified before the UPDATE (RequireAuthenticRange), and a refusal
            // rolls the uncommitted transaction back.
            var verdict = _store.ReadChainVerdict(connection, transaction);
            try
            {
                var (value, codec) = _store.EncodeForRewrite(newPayload, rowScope, storedCodec, transaction);
                var range = _store.RequireAuthenticRange(connection, transaction, reSignFrom: sequence, keepFrom: 0, verdict, committedSummary: null);
                SqliteEventStore.UpdateStoredPayload(connection, transaction, sequence, value, codec);
                var anchored = _store.ReChainFrom(connection, transaction, range);
                transaction.Commit();
                _store.RememberVerifiedHead(anchored);
            }
            catch
            {
                // The encode may have minted this scope's key inside the transaction that is now rolling back; drop
                // it from the cache under the write gate so no later append encrypts under an unsaved key.
                _store.ForgetCachedDataKeys([rowScope]);
                throw;
            }

            return 1;
        });

        if (rewritten == 0)
            throw new InvalidOperationException($"Cannot rewrite payload: no event at sequence {sequence}.");
    }

    /// <inheritdoc/>
    public PayloadRewriteProgress RewritePayloads(
        IEnumerable<PayloadRewrite> rewrites,
        PayloadRewriteOptions? options = null,
        IProgress<PayloadRewriteProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        _store.ThrowIfReadOnly();
        ArgumentNullException.ThrowIfNull(rewrites);
        options ??= DefaultRewriteOptions;
        if (options.MaxRowsPerTransaction < 1)
            throw new ArgumentOutOfRangeException(
                nameof(options), options.MaxRowsPerTransaction,
                "PayloadRewriteOptions.MaxRowsPerTransaction must be at least 1.");
        if (options.MaxTransactionDuration < TimeSpan.Zero && options.MaxTransactionDuration != Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(
                nameof(options), options.MaxTransactionDuration,
                "PayloadRewriteOptions.MaxTransactionDuration must be zero or positive, or Timeout.InfiniteTimeSpan for no time limit.");

        // Committed totals, advanced only after a window commits, so a failure message and the returned progress never
        // count work that rolled back.
        var committed = new PayloadRewriteProgress(0, 0, 0, 0, IsChainComplete: true);
        using var source = new PayloadRewriteSource(rewrites, () => CommittedSummary(committed));

        // The cursor the previous window stopped at while applying rewrites; null before the first window and after a
        // window that only finished a re-chain left in progress (the next one then starts at the lowest rewrite).
        long? continueAt = null;
        // Running estimate of commit time / work time, so each window's work leaves room in the budget for its commit.
        var commitCostRatio = SqliteEventStore.InitialCommitCostRatio;
        // How many rewrites to prefetch off-lock per window: never more than a window could apply, and capped so a huge
        // row budget does not buffer an unbounded number of payloads.
        var prefetch = Math.Min(options.MaxRowsPerTransaction, MaxPrefetchedRewrites);
        while (true)
        {
            // Cancellation is honoured only between transactions: one that has begun commits or rolls back whole, and
            // every commit leaves the log as consistent as it found it, so stopping here never needs cleanup.
            cancellationToken.ThrowIfCancellationRequested();

            // The caller's enumerable runs here, outside the write lock, never inside a window (see PayloadRewriteSource).
            source.Fill(prefetch);
            var window = _store.RewriteWindow(
                source, continueAt, options, commitCostRatio, () => CommittedSummary(committed));
            if (window.Idle)
                return committed; // no rewrites left and no re-chain in progress: nothing was (or is) to be done

            // Track the commit cost pessimistically (see SqliteEventStore.NextCommitCostRatio).
            commitCostRatio = SqliteEventStore.NextCommitCostRatio(commitCostRatio, window.WorkTime, window.CommitTime);

            committed = new PayloadRewriteProgress(
                committed.RewrittenCount + window.Rewritten,
                committed.CommittedTransactions + 1,
                window.Rewritten > 0 ? window.LastRewrittenSequence : committed.LastRewrittenSequence,
                window.RechainedThroughSequence,
                window.ReachedHead);
            progress?.Report(committed);

            if (window.ReachedHead)
            {
                // The walk reached the head. Done only when the caller's sequence is truly exhausted: Peek() also
                // returns null when the off-lock buffer is merely empty (it drained on the head row) while unread
                // entries remain. Treating that as exhaustion silently dropped those entries, unvalidated. So when a
                // refill is needed, loop: the next window fills off-lock, and an entry past the head is refused as
                // "no event at sequence N", exactly as the contract says. Otherwise a pending re-chain was finished
                // and rewrites below it are still waiting: a fresh walk starts at the lowest of them.
                if (!source.NeedsFill && source.Peek() is null)
                    return committed;
                continueAt = null;
            }
            else
            {
                continueAt = window.NextCursor == 0 ? null : window.NextCursor;
            }
        }
    }

    private static readonly PayloadRewriteOptions DefaultRewriteOptions = new();

    // The off-lock prefetch cap for RewritePayloads: at kilobyte-sized payloads a few megabytes of buffered rewrites, and
    // comfortably more than a 200 ms window applies on the measured hardware.
    internal const int MaxPrefetchedRewrites = 4096;

    // The "what already happened" tail of a batch-rewrite failure message, so a caller can resume correctly: the
    // committed count and the resume point. It says nothing of whether the log verifies: VerifyIntegrity answers that.
    private static string CommittedSummary(PayloadRewriteProgress committed) =>
        committed.CommittedTransactions == 0
            ? "No transaction of this call had committed."
            : $"{committed.RewrittenCount} rewrite(s) in {committed.CommittedTransactions} transaction(s) are committed "
              + $"(last rewritten sequence {committed.LastRewrittenSequence}); resume with the rewrites after that sequence.";

    /// <inheritdoc/>
    public void ShredStreamKey(string scope)
    {
        _store.ThrowIfReadOnly();
        EventData.ValidateStreamId(scope);
        _store.ShredScope(scope);
    }

    /// <inheritdoc/>
    public void RevokeScopeKey(string scope)
    {
        _store.ThrowIfReadOnly();
        EventData.ValidateStreamId(scope);
        _store.RevokeScope(scope);
    }

    /// <inheritdoc/>
    public void ShredKeyScope(string streamId, string keyScope)
    {
        _store.ThrowIfReadOnly();
        ArgumentException.ThrowIfNullOrWhiteSpace(streamId);
        EventData.ValidateStreamId(streamId);
        EventData.ValidateKeyScope(keyScope);
        _store.ShredScope(new PayloadKeyScope(streamId, keyScope));
    }

    /// <inheritdoc/>
    public void RevokeKeyScope(string streamId, string keyScope)
    {
        _store.ThrowIfReadOnly();
        ArgumentException.ThrowIfNullOrWhiteSpace(streamId);
        EventData.ValidateStreamId(streamId);
        EventData.ValidateKeyScope(keyScope);
        _store.RevokeScope(new PayloadKeyScope(streamId, keyScope));
    }

    /// <inheritdoc/>
    public void RechainLog()
    {
        _store.ThrowIfReadOnly();
        _store.ExecuteWrite(connection =>
        {
            // One transaction for the whole conversion: a crash mid-rechain can never leave a log that
            // verifies under neither the old nor the new configuration. IMMEDIATE (deferred:false), matching the
            // append path: the re-chain reads the committed rows then rewrites them, so it must hold SQLite's
            // write lock from BEGIN — a deferred (read-then-upgrade) transaction would let a writer on another
            // connection/process commit under the read snapshot and abort the upgrade (SQLITE_BUSY_SNAPSHOT /
            // "database is locked"). Microsoft.Data.Sqlite's bare BeginTransaction() already defaults to
            // deferred:false (it only defers for ReadUncommitted), but it is stated explicitly here because a
            // bare BeginTransaction() reads as DEFERRED to a reviewer, though Microsoft.Data.Sqlite defaults to
            // IMMEDIATE. Guarded by
            // SqliteConcurrencyTests.Maintenance_rechain_serializes_with_a_concurrent_writer_on_another_connection.
            using var transaction = connection.BeginTransaction(deferred: false);
            var anchored = _store.ReChainFrom(connection, transaction, SqliteEventStore.ReSignRange.WholeLogAsStored);
            transaction.Commit();
            _store.RememberVerifiedHead(anchored);
            return true;
        });
    }

    /// <inheritdoc/>
    public long TruncateBelow(long keepFromSequence, long coveredThroughSequence)
    {
        _store.ThrowIfReadOnly();
        // The guard that keeps scavenge safe: removing sequence < keepFromSequence drops everything up to
        // keepFromSequence - 1, so refuse unless a snapshot proves that whole prefix is reconstructable. The
        // consumer passes the lowest watermark across all of its projections, so "covered" means "all covered".
        if (coveredThroughSequence < keepFromSequence - 1)
            throw new InvalidOperationException(
                $"Refusing to truncate below {keepFromSequence}: snapshots only cover through {coveredThroughSequence}. "
                + $"Snapshot every projection to at least sequence {keepFromSequence - 1} first.");

        return _store.ExecuteWrite(connection =>
        {
            // Deletion + chain re-anchor commit as ONE unit (ADR-0017): the first retained row's hash
            // chained from a row that no longer exists, so the whole retained log is re-chained from
            // genesis in the same transaction (truncation is rare and already O(removed); the re-chain
            // is O(retained)). IMMEDIATE (deferred:false), like the append path: this delete-then-rewrite must
            // hold the write lock from BEGIN so a concurrent writer can't commit under its read snapshot (see
            // RechainLog for why).
            using var transaction = connection.BeginTransaction(deferred: false);

            // Removing nothing writes nothing and is not refused. Otherwise, before the DELETE, the configuration and
            // head-anchor test runs and the stored links of the rows it keeps are verified, from the link into
            // keepFromSequence to the head (RequireAuthenticRange); the rows it erases are not.
            if (!HasEventBelow(connection, transaction, keepFromSequence))
                return 0L;

            var verdict = _store.ReadChainVerdict(connection, transaction);
            var range = _store.RequireAuthenticRange(connection, transaction, reSignFrom: 0, keepFrom: keepFromSequence, verdict, committedSummary: null);
            // The last sequence of each stream that the DELETE below empties is written first, in this transaction, as
            // that stream's floor. The DELETE stays a command of its own, so `removed` counts events only.
            SqliteEventStore.RecordStreamFloors(connection, transaction, keepFromSequence);
            long removed;
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = "DELETE FROM events WHERE sequence < $keep;";
                cmd.Parameters.AddWithValue("$keep", keepFromSequence);
                removed = cmd.ExecuteNonQuery();
            }

            var anchored = _store.ReChainFrom(connection, transaction, range);
            transaction.Commit();
            _store.RememberVerifiedHead(anchored);
            return removed;
        });
    }

    /// <inheritdoc/>
    public long TruncateBelow(long keepFromSequence, IReadOnlyCollection<string> coveredProjections)
    {
        _store.ThrowIfReadOnly();
        ArgumentNullException.ThrowIfNull(coveredProjections);
        if (coveredProjections.Count == 0)
            throw new ArgumentException(
                "Provide at least one projection name to verify coverage for: a snapshot-verified truncation with "
                + "no projections to cover cannot prove the dropped prefix is reconstructable. Use the numeric "
                + "(consumer-asserted) overload only if you have already proven coverage yourself.", nameof(coveredProjections));

        // Everything through `required` is dropped, so every named projection must have a snapshot covering it
        // (ADR-0070). When keepFromSequence <= 1 nothing is dropped (sequences are 1-based), so required < 1 and
        // no coverage is needed — the loop is skipped and the delete is a no-op.
        var required = keepFromSequence - 1;
        if (required >= 1)
        {
            foreach (var projectionName in coveredProjections)
            {
                ArgumentException.ThrowIfNullOrEmpty(projectionName, nameof(coveredProjections));

                // Verify against the snapshot rows — do not trust a caller-asserted number. A projection with no
                // snapshot reads back as -1 (see HighestSnapshotWatermark), which can never satisfy required >= 1,
                // so it is refused. Nothing is deleted: the throw happens before the delete transaction opens.
                var covered = HighestSnapshotWatermark(projectionName);
                if (covered < required)
                    throw new InvalidOperationException(
                        $"Refusing to truncate below {keepFromSequence}: projection '{projectionName}' is "
                        + $"snapshot-covered only through {(covered < 0 ? "no snapshot" : covered.ToString(CultureInfo.InvariantCulture))}, "
                        + $"but truncation drops events through {required}. Snapshot '{projectionName}' to at least "
                        + $"sequence {required} first, or use the consumer-asserted numeric overload if coverage is proven elsewhere.");
            }
        }

        // Coverage proven (or nothing to drop): reuse the numeric overload's atomic delete + re-chain. Passing
        // coveredThroughSequence = keepFromSequence - 1 satisfies its inequality exactly (it is not < itself).
        return TruncateBelow(keepFromSequence, keepFromSequence - 1);
    }

    // Whether any event lies below `keepFromSequence`: one probe of the sequence primary key, EXISTS stopping at the
    // first row.
    private static bool HasEventBelow(SqliteConnection connection, SqliteTransaction transaction, long keepFromSequence)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM events WHERE sequence < $keep);";
        cmd.Parameters.AddWithValue("$keep", keepFromSequence);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    // The highest snapshot watermark for a projection, or -1 when it has none (ADR-0070 coverage verification).
    // Read directly from the snapshots table in the store's database — the maintenance door already reaches the
    // store's connections. -1 (not 0) for "no snapshot" so a keyless projection can never satisfy required >= 1;
    // a genuine snapshot at sequence 0 reads back as 0 (covers only the empty prefix).
    private long HighestSnapshotWatermark(string projectionName) => _store.ExecuteRead(connection =>
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(through_sequence), -1) FROM snapshots WHERE name = $name;";
        cmd.Parameters.AddWithValue("$name", projectionName);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    });

    /// <inheritdoc/>
    /// <remarks>
    /// On a writable store, a data source that is a SQLite <c>file:</c> URI, other than an in-memory one, is refused with
    /// <see cref="ArgumentException"/> before any file is named; a read-only store throws
    /// <see cref="StoreReadOnlyException"/> first. A range that selects no events (inverted, or entirely
    /// outside the log) writes an empty archive rather than
    /// throwing. A range whose NDJSON would be longer than <see cref="SegmentArchive.MaxSegmentLength"/> fails with
    /// <see cref="InvalidOperationException"/> and leaves no file, because <see cref="SegmentArchive.Read(string)"/> could not
    /// restore it; archive a smaller range. A lower bound at or below 1 starts at the log's first event. The result's
    /// <see cref="ArchiveResult.ToSequence"/> is the highest event the archive holds, or 0 when it holds none, so a
    /// truncation below <c>ToSequence + 1</c> drops no event from <c>fromSequence</c> on that the archive lacks. The
    /// export is staged under a new name, <c>&lt;archive&gt;.&lt;8 characters&gt;.&lt;3 characters&gt;.partial</c>, whose
    /// middle is the random name <see cref="Path.GetRandomFileName"/> makes (lowercase letters and digits), and published
    /// under the archive's name only if no file is there. A file already there is never changed: when it holds exactly the events of this
    /// export the call returns it, and otherwise the call throws <see cref="IOException"/>. When the log holds none of
    /// the range, that file is the only copy of the range this log has, and the refusal says to keep it; otherwise the
    /// refusal says to move the file aside, keep it, and run the call again. If the final directory sync fails after
    /// the publish, the archive is complete under its final name but the publish may not survive a power loss, and the
    /// call throws; run it again. The staging file is deleted before the call returns or throws; a delete the operating
    /// system refuses leaves it, a plaintext copy of an export. Delete such a leftover only while no ArchiveSegment of
    /// that range runs, and only a file of exactly the staging form above: a file of any other form, such as an archive
    /// moved aside after a refusal, is not a staging file.
    /// </remarks>
    public ArchiveResult ArchiveSegment(long fromSequence, long toSequence, bool allowPlaintextExport = false)
    {
        // A read-only store writes no file at all, and an acknowledged plaintext export is still a file (ADR-0101).
        _store.ThrowIfReadOnly();

        // The archive's name is built from the data source, so a `file:` URI is refused before any name exists: its query,
        // which can carry a key, would otherwise become part of a file name and of every message that names the file.
        FileNamedDataSource.RefuseUri(
            _store.DataSource, nameof(ArchiveSegment), "SqliteDatabaseOptions.DataSource", nameof(SqliteDatabaseOptions.DataSource));

        // Fail loud, not silent: the export decodes events, so on an encrypted store this would drop a plaintext
        // NDJSON+zstd sidecar next to the encrypted database, quietly undoing "encrypted at rest". Either layer
        // counts: a Password-encrypted file and per-stream payload encryption both mean the data is not readable at
        // rest today. Archives are plaintext by design (ADR-0018 / D3: keys stay in the OS keystore and never travel
        // with the archive), so the consumer must explicitly acknowledge it and protect the file themselves.
        if ((_store.FileEncryptedAtRest || _store.PayloadEncryptionEnabled) && !allowPlaintextExport)
            throw new InvalidOperationException(
                "ArchiveSegment on an encrypted store (a database Password or payload encryption) would write a PLAINTEXT " +
                "archive (the export decodes events; archives are plaintext by design, ADR-0018). Pass " +
                "allowPlaintextExport: true to acknowledge, then protect the archive yourself (for example with age, gpg " +
                "or an encrypted volume).");
        var path = SegmentArchive.PathFor(_store.DataSource, fromSequence, toSequence);
        var stagingPath = StagingPathFor(path);

        // Stream the segment page-by-page straight into the zstd writer so neither the decoded events, the NDJSON text,
        // nor the compressed bytes are ever held whole: memory stays O(page) for any segment size. PageEvents reads
        // bounded pages off the read path (each a consistent WAL snapshot); the export touches only its staging file
        // beside the DB, never the database itself. CreateNew fails rather than open a file already at the staging name,
        // so the export never writes into a file this call did not create, and it is opened before the try so the
        // cleanup below only ever deletes a file this call created. No BOM: SegmentArchive.Read decodes the raw bytes,
        // and a BOM would prefix the first NDJSON record.
        var eventCount = 0;
        var highestSequence = 0L;
        var file = CreateStagingFile(stagingPath);
        try
        {
            long compressedBytes;
            using (file)
            {
                using (var zstd = SegmentArchive.CompressTo(file)) // leaveOpen: file is flushed/measured below
                using (var writer = new StreamWriter(zstd, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    NdjsonEventFormat.WriteAll(writer, CountingPages(fromSequence, toSequence, (count, sequence) =>
                    {
                        eventCount = count;
                        highestSequence = sequence;
                    }));
                }

                // The zstd stream's Dispose above flushed its final frame into `file`. Force it to stable storage
                // (FlushFileBuffers on Windows, fsync on Unix) before the publish below: otherwise a file system that
                // orders the new name ahead of the data (ext4 delayed allocation, XFS) can surface the final name over
                // an empty or truncated file after a power loss. Then capture the on-disk size before the handle
                // closes (Windows cannot rename a file still open for exclusive access).
                file.Flush(flushToDisk: true);
                compressedBytes = file.Length;
            }

            // The zstd frame is complete and durable under a name no reader watches. The publish creates the archive's
            // name only if no file is there, so a failed export never leaves a truncated ".ndjson.zst" that
            // SegmentArchive.Read would treat as a finished archive, and an existing file at the name keeps its bytes.
            var fileBytes = PublishArchive(stagingPath, path) == PublishOutcome.Created
                ? compressedBytes
                : RequireIdenticalArchive(path, stagingPath, fromSequence, toSequence, eventCount);

            // The staging name is removed before the directory sync below, so the sync makes its removal durable and a
            // power loss after the return cannot bring the plaintext staging name back. On the publish road the name is
            // usually gone already (the move took it, or the publish unlinked it); on the reuse road it is still there.
            FileCleanup.TryDelete(stagingPath);

            // On POSIX a new name is durable only once its directory is synced; without this a power loss could undo
            // the publish after the caller has gone on to TruncateBelow the archived range. An archive this call found
            // already published is synced too, because the call that published it may have failed before its own sync.
            DurableFileSystem.SyncDirectoryEntry(Path.GetDirectoryName(Path.GetFullPath(path))!);
            // The end the result reports is the highest event exported (0 when none), not the requested bound, so a
            // truncation by it drops no event from fromSequence on that the archive lacks.
            return new ArchiveResult(Path.GetFullPath(path), fromSequence, highestSequence, eventCount, fileBytes);
        }
        finally
        {
            // Whatever happened (the export failed, the archive was published, or a file was already at the name), the
            // staging file is deleted: on an encrypted store it is an unmanaged plaintext copy of the events. A return
            // removed it before the directory sync already; this delete covers a throw. A delete the operating system
            // refuses leaves it in place (FileCleanup.TryDelete), under the staging form the remarks name.
            FileCleanup.TryDelete(stagingPath);
        }
    }

    // The staging suffix: the last part of every staging name ArchiveSegment writes before it publishes the archive.
    private const string PartialSuffix = ".partial";

    // A staging name of its own for one ArchiveSegment call: the archive's name, a random part, then PartialSuffix. Two
    // calls never share a staging file, and a file already at the archive's name or at an older build's fixed
    // "<archive>.partial" is never opened for writing.
    private static string StagingPathFor(string archivePath) => archivePath + "." + Path.GetRandomFileName() + PartialSuffix;

    // Creates the staging file for writing, failing if any file is already at its name. A failure (a folder that
    // refuses the create, a name too long for the file system) is reported as an archive failure that names the
    // staging file; nothing was written or published.
    private static FileStream CreateStagingFile(string stagingPath)
    {
        try
        {
            return new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException(
                $"ArchiveSegment could not create its staging file '{Path.GetFullPath(stagingPath)}': {ex.Message} Nothing "
                + "was published.", ex);
        }
    }

    // Publishes the staging file under the archive's name only if no file is there (DurableFileSystem.PublishNoClobber).
    // Any other failure of the publish is reported as an archive failure that names the archive; nothing is published.
    private static PublishOutcome PublishArchive(string stagingPath, string archivePath)
    {
        try
        {
            return DurableFileSystem.PublishNoClobber(stagingPath, archivePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException(
                $"ArchiveSegment could not publish the archive '{Path.GetFullPath(archivePath)}': {ex.Message} Nothing was "
                + "published under that name.", ex);
        }
    }

    // The size of the file already at the archive's name when it decodes to exactly what this call exported, so the
    // call can return it as the archive. Any other file, or one that cannot be opened or decoded, is refused, with the
    // cause as the inner exception; the file's bytes are never changed. The staging file is opened first, outside that
    // refusal, so a failure to open this call's own export is reported as such, not as a fault of the existing file. An
    // identical file is flushed to stable storage before it is returned, because this call only read it.
    private static long RequireIdenticalArchive(
        string archivePath, string stagingPath, long fromSequence, long toSequence, int eventCount)
    {
        using var candidate = OpenStagingForCompare(stagingPath, archivePath);
        var logHoldsRange = eventCount > 0;
        bool identical;
        long archiveBytes;
        try
        {
            identical = SegmentArchive.HasSameContent(archivePath, candidate, out archiveBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw ArchiveConflict(archivePath, fromSequence, toSequence, logHoldsRange, ex);
        }

        if (!identical)
            throw ArchiveConflict(archivePath, fromSequence, toSequence, logHoldsRange, cause: null);

        FlushExistingArchive(archivePath);
        return archiveBytes;
    }

    // Forces the bytes of the identical archive already at the name to stable storage (FlushFileBuffers on Windows, fsync
    // on Unix), the same flush the export gives its staging file. A file restored by a copy can still sit in the file
    // system cache, and the caller can truncate the range as soon as this call returns. FileStream flushes to disk only
    // through a handle open for writing, so the file is opened for writing; nothing is written to it. A failure is a
    // refusal that names the file.
    private static void FlushExistingArchive(string archivePath)
    {
        try
        {
            using var archive = new FileStream(archivePath, FileMode.Open, FileAccess.Write, FileShare.Read);
            archive.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException(
                $"The file '{Path.GetFullPath(archivePath)}' holds exactly the events this ArchiveSegment exported, but "
                + $"could not be flushed to stable storage: {ex.Message} Its bytes were left unchanged. Do not truncate "
                + "this range on this result. The flush opens the file for writing: fix what the error names, then run "
                + "ArchiveSegment again.", ex);
        }
    }

    // Opens this call's staging file to read it back for the compare. A failure names the staging file and says the
    // file at the archive's name was left unchanged.
    private static FileStream OpenStagingForCompare(string stagingPath, string archivePath)
    {
        try
        {
            return File.OpenRead(stagingPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException(
                $"ArchiveSegment could not read back its export '{Path.GetFullPath(stagingPath)}' to compare it with the "
                + $"file '{Path.GetFullPath(archivePath)}': {ex.Message} That file was left unchanged. Do not truncate "
                + "this range on this result; run ArchiveSegment again.", ex);
        }
    }

    // The refusal for a file at the archive's name that is not this export. When the log holds none of the range, that
    // file is the only copy of it, so the words say to keep it and never to run the call again, which would refuse
    // the same way. Otherwise the log holds the range now, so the file can be moved aside and the range archived again;
    // the moved file is kept, because it can hold events of the range that the log no longer has.
    private static IOException ArchiveConflict(
        string archivePath, long fromSequence, long toSequence, bool logHoldsRange, Exception? cause)
    {
        var fullPath = Path.GetFullPath(archivePath);
        var range = string.Create(CultureInfo.InvariantCulture, $"{fromSequence}..{toSequence}");
        var message = logHoldsRange
            ? $"The file '{fullPath}' does not hold the events {range} the log holds now, or it cannot be read as an "
                + "archive. It was left unchanged. Do not truncate this range on this result: move the existing file "
                + "aside and keep it, because it can hold events the log no longer has, then run ArchiveSegment again."
            : $"The log holds no events in {range} now, and the file '{fullPath}' is not an empty archive of that range, "
                + "or it cannot be read as an archive. It is the only copy of that range this log has: keep it, and read "
                + "it back with SegmentArchive.Read. It was left unchanged.";
        return new IOException(message, cause);
    }

    /// <inheritdoc/>
    public StorageStats GetStorageStats()
    {
        // One read connection for the whole snapshot so page counts and row counts come from one moment.
        var (pageCount, pageSize, count, lowest, highest) = _store.ExecuteRead(connection =>
        {
            // Logical DB size = page_count * page_size (more faithful than the file length, which can lag VACUUM).
            var pages = ScalarLong(connection, "PRAGMA page_count;");
            var size = ScalarLong(connection, "PRAGMA page_size;");

            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*), COALESCE(MIN(sequence), 0), COALESCE(MAX(sequence), 0) FROM events;";
            using var reader = cmd.ExecuteReader();
            reader.Read();
            return (pages, size, reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
        });

        return new StorageStats
        {
            DatabaseFileBytes = pageCount * pageSize,
            WalFileBytes = WalBytes(),
            EventCount = count,
            LowestSequence = lowest,
            HighestSequence = highest,
        };
    }

    /// <inheritdoc/>
    public IReadOnlyList<StreamSize> GetStreamSizes() => _store.ExecuteRead(connection =>
    {
        using var cmd = connection.CreateCommand();
        // `LENGTH(CAST(payload AS BLOB))` is the stored byte count (after the codec, where one shrank the payload), which
        // is exactly what a size-based retention trigger should see. The CAST matters: a verbatim payload is TEXT, and
        // LENGTH of TEXT counts characters, so a non-ASCII payload would under-count. Grouped by the opaque stream id.
        cmd.CommandText =
            """
            SELECT stream_id, COUNT(*), COALESCE(SUM(LENGTH(CAST(payload AS BLOB))), 0)
            FROM events
            GROUP BY stream_id
            ORDER BY stream_id ASC;
            """;

        var sizes = new List<StreamSize>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            sizes.Add(new StreamSize(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
        return (IReadOnlyList<StreamSize>)sizes;
    });

    /// <inheritdoc/>
    public void Reclaim()
    {
        _store.ThrowIfReadOnly();

        // VACUUM + wal_checkpoint(TRUNCATE) resets the -wal that the replication pump tracks by byte offset; running
        // it under an active pump would leave the pump shipping salt-reset/misaligned frames (or silently skipping
        // unshipped ones) and corrupt the replica (ADR-0042). Refuse, with a path forward: stop replication, reclaim,
        // reopen — the pump then re-snapshots a fresh generation aligned to the reclaimed file.
        if (_store.IsReplicating)
        {
            throw new InvalidOperationException(
                "Reclaim() cannot run while durable replication is active: VACUUM + WAL truncation reset the WAL the " +
                "replication pump tracks, which would corrupt the replica. Dispose the store (stopping replication) " +
                "first, reclaim, then reopen: the pump re-snapshots a fresh generation on the reclaimed file.");
        }

        // Three steps under one hold of the writer connection. The first TRUNCATE checkpoint is a probe: a Reclaim
        // refused there adds nothing to the -wal, and a retry while the same reader stays refuses there. VACUUM then
        // rewrites the database file, returning pages freed by truncation to the OS (it cannot run inside a
        // transaction; the connection is in autocommit here), and its new pages pass through the -wal. The last TRUNCATE
        // checkpoint copies them into the file and resets the -wal to empty; Reclaim returns only when it reported busy
        // 0, so in WAL mode no byte a shred freed stays in the -wal. Each checkpoint waits for other connections up to
        // SqliteDatabaseOptions.BusyTimeoutMs, and VACUUM waits for the write lock as any write does; acceptable for a
        // rare, explicitly-invoked maintenance operation.
        _store.ExecuteWrite(connection =>
        {
            ThrowIfCheckpointBlocked(connection);
            using (var vacuum = connection.CreateCommand())
            {
                vacuum.CommandText = "VACUUM;";
                vacuum.ExecuteNonQuery();
            }

            ThrowIfCheckpointBlocked(connection);
            return 0;
        });
    }

    // Refuses Reclaim when a TRUNCATE checkpoint did not reset the -wal (SqliteEventStore.CheckpointTruncate). A database
    // not in WAL mode reports busy 0 and passes.
    private void ThrowIfCheckpointBlocked(SqliteConnection connection)
    {
        if (!SqliteEventStore.CheckpointTruncate(connection))
            throw WalCheckpointBlocked();
    }

    // The refusal of a blocked TRUNCATE checkpoint: a StoreBusyException, the store's one type for contention that a
    // retry can clear, wrapping a SQLITE_BUSY error that stands for the busy column the pragma reported. The database is
    // named as FileNamedDataSource.ForMessage shows it, so a URI query never reaches the message.
    private StoreBusyException WalCheckpointBlocked() => new(
        $"Reclaim could not truncate the write-ahead log of '{FileNamedDataSource.ForMessage(_store.DataSource)}': "
        + "PRAGMA main.wal_checkpoint(TRUNCATE) reported it busy, because another connection was reading the database or "
        + "running its own checkpoint. The -wal can still hold bytes that a shred freed. Close the other connections to "
        + "this database, then run Reclaim again; "
        + $"{nameof(SqliteDatabaseOptions)}.{nameof(SqliteDatabaseOptions.BusyTimeoutMs)} sets how long each checkpoint "
        + "waits for them.",
        new SqliteException("PRAGMA main.wal_checkpoint(TRUNCATE) reported the write-ahead log busy.", SqliteResultCodes.Busy));

    // Internal page size for the cold-archive export — events are read in bounded windows of this many rows
    // (ADR-0005 ReadRangePage) so an arbitrarily long segment never materializes in RAM. The same order of
    // magnitude as the replayer's page: large enough that per-page query overhead is lost against the
    // serialize+compress work, small enough that the in-flight working set is a few hundred KB.
    internal const int ArchivePageSize = 1000;

    // Lazily yields every event in the closed range [from, to] in ascending order by paging through
    // ReadRangePage (SqliteEventStore.KeysetPages), reporting the running total and the event's sequence to
    // <paramref name="reportProgress"/> after each event so the caller can record EventCount and the highest sequence
    // without a second pass or buffering the segment. Yielding (not returning a list) is what lets
    // NdjsonEventFormat.WriteAll consume it page-by-page with bounded memory.
    private IEnumerable<EventEnvelope> CountingPages(long fromSequence, long toSequence, Action<int, long> reportProgress)
    {
        var count = 0;
        // Keyset paging is exclusive of its cursor, so start after fromSequence - 1 to include fromSequence itself.
        // Sequences start at 1 (AUTOINCREMENT), so any lower bound at or below 1 starts after 0, the log's beginning;
        // the clamp also keeps fromSequence - 1 from wrapping when fromSequence is long.MinValue.
        var pages = SqliteEventStore.KeysetPages(Math.Max(fromSequence, 1) - 1, () => toSequence, ArchivePageSize,
            (cursor, upper) => _store.ReadRangePage(cursor, upper, ArchivePageSize));
        foreach (var page in pages)
        {
            foreach (var @event in page)
            {
                count++;
                reportProgress(count, @event.Sequence);
                yield return @event;
            }
        }
    }

    private static long ScalarLong(SqliteConnection connection, string pragma)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = pragma;
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // The size of the -wal SQLite writes, named after the file it opened; 0 for a database with no file, and 0 while no
    // -wal exists.
    private long WalBytes()
    {
        if (_store.DatabaseFile is not { } databaseFile)
            return 0;

        var wal = SqliteSidecar.WalPath(databaseFile);
        return File.Exists(wal) ? new FileInfo(wal).Length : 0;
    }
}
