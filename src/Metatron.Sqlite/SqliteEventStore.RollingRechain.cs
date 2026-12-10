using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Metatron.Maintenance;
using Metatron.Security;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

// The bounded (rolling) re-chain behind ICompactionMaintenance.RewritePayloads (ADR-0086). A plain re-chain recomputes
// every hash from a row to the head in ONE transaction, holding the write lock for the whole suffix. The rolling form
// walks the same suffix in short transactions and persists a MAC-authenticated marker at the single point where the
// updated prefix meets the not-yet-updated suffix, so a log that verified before the call verifies after every commit,
// and appenders run between transactions. Kept in its own file: the marker's storage, the window, and the verifier's
// view of the marker are one nameable job.
public sealed partial class SqliteEventStore
{
    // Rows read per internal page of a window. The time budget is checked between pages, so this bounds how far past
    // MaxTransactionDuration one transaction can run: a page is one hash + one UPDATE per row (plus a re-encode for a
    // rewritten row), small next to a 200 ms budget, and large enough that per-page query overhead stays negligible.
    // Memory per page is 129 full frames including stored payload bytes (fine for kilobyte payloads; multi-megabyte
    // payloads make a page correspondingly large).
    internal const int RollingRechainPageRows = 128;

    // One committed window of a rolling rewrite — or Idle: no rewrites were supplied (or remain) and no re-chain is in
    // progress, so nothing was written and nothing committed.
    internal readonly record struct RewriteWindowResult(
        long RowsRechained,
        long Rewritten,
        long LastRewrittenSequence,
        long RechainedThroughSequence,
        bool ReachedHead,
        long NextCursor,
        TimeSpan WorkTime,
        TimeSpan CommitTime,
        bool Idle = false);

    // The persisted break of a bounded re-chain in progress (ADR-0086), as read from chain_rechain.
    internal readonly record struct RechainBreak(long BreakSequence, byte[] OldPredecessorHash, byte[] NewPredecessorHash, byte[] Marker);

    // Test-only seam (ADR-0086): invoked inside a rolling-rewrite window after each page's rows are rewritten and
    // re-hashed, before the next page or the commit. A test throws from it to force a rollback after writes (the
    // key-mint rollback regression) or appends from another connection to prove the window holds the write lock.
    // Null in production: one null-check per page on a maintenance-only path, never the append hot path.
    internal Action? AfterRewriteWindowPageForTests { get; set; }

    // Runs ONE transaction of a rolling rewrite under the write gate and returns what it committed. `continueAt` is the
    // cursor this call's previous window stopped at while applying rewrites (null on the first window, or after a
    // pending re-chain was finished). The cursor is decided inside the transaction, from the marker as it stands under
    // the write lock, which is what keeps two store instances or processes from ever creating a second break.
    // `commitCostRatio` is the caller's running estimate of commit time / work time: the commit writes the
    // transaction's dirty pages to the WAL and syncs, a cost that grows with the work done (measured: 50-100% of the
    // work time on a page-encrypted store), so the work phase stops early enough for work + commit to fit the budget.
    // `committedSummary` is the tail of this window's failure messages: what the call had committed before it.
    internal RewriteWindowResult RewriteWindow(
        PayloadRewriteSource source, long? continueAt, PayloadRewriteOptions options, double commitCostRatio,
        Func<string> committedSummary) =>
        ExecuteWrite(connection =>
        {
            // IMMEDIATE (deferred:false), like every re-chain: rows are read and then rewritten, so SQLite's write lock
            // is held from BEGIN (see SqliteMaintenance.RechainLog). The hold budget starts once the lock is ours.
            using var transaction = connection.BeginTransaction(deferred: false);
            var started = Stopwatch.GetTimestamp();
            var touchedScopes = new HashSet<PayloadKeyScope>();
            try
            {
                var pending = ReadRechainBreak(connection, transaction);

                // Choose where this window starts. The log may carry only ONE break, so:
                //  • a break exists and this call was continuing somewhere else → another writer moved it: refuse;
                //  • a break exists and the next rewrite is at or above it → walk from the break, applying rewrites;
                //  • a break exists and the next rewrite lies below it → first finish that re-chain (no rewrites
                //    applied), so a walk starting lower never leaves a second break;
                //  • no break, but this call was continuing → a single-transaction re-chain folded it; the log is whole,
                //    so carry on from our cursor;
                //  • no break, fresh start → begin at the lowest rewrite (nothing to do when there is none).
                long cursor;
                bool applyRewrites;
                if (pending is { } existing)
                {
                    if (continueAt is { } expected && expected != existing.BreakSequence)
                        throw new InvalidOperationException(
                            $"Cannot continue the payload rewrite: another bounded re-chain (from a different store instance "
                            + $"or process) moved the in-progress break to sequence {existing.BreakSequence} while this call "
                            + $"expected {expected}. Two bounded re-chains never interleave; run one at a time. "
                            + committedSummary());

                    var lowestRewrite = source.Peek();
                    applyRewrites = lowestRewrite is null || lowestRewrite.Sequence >= existing.BreakSequence;
                    cursor = existing.BreakSequence;
                }
                else if (continueAt is { } resume)
                {
                    applyRewrites = true;
                    cursor = resume;
                }
                else if (source.Peek() is { } first)
                {
                    applyRewrites = true;
                    cursor = first.Sequence;
                }
                else
                {
                    return new RewriteWindowResult(0, 0, 0, 0, ReachedHead: true, NextCursor: 0, TimeSpan.Zero, TimeSpan.Zero, Idle: true);
                }

                // The configuration test reads the committed head before this window's first write and is thrown just
                // before each write, so the encoder's refusal for a row stays ahead of it.
                var verdict = ReadChainVerdict(connection, transaction);

                // The predecessor of the walk: the newest row strictly below the cursor. Its stored hash is already in
                // final form (it is below any break), so it seeds the recomputation.
                var predecessor = ReadPredecessorRow(connection, transaction, cursor);
                if (predecessor is { ChainHash: null } unchainedPredecessor)
                    throw UnchainedRowRefusal(verdict, unchainedPredecessor.Sequence, committedSummary);
                var previous = predecessor is { ChainHash: { } seedHash }
                    ? RequireWellFormedSeed(predecessor.Value.Sequence, seedHash)
                    : ChainHash.Genesis;
                (long Sequence, byte[] ChainHash)? anchoredHead = null;

                // Fail closed rather than re-bless tampering: a break must carry an authentic marker whose recorded prefix
                // hash matches what is stored. Anything else means the marker or the rows around it were altered outside
                // a sanctioned write, and re-chaining over them would launder that. VerifyIntegrity reports the same.
                if (pending is { } check
                    && (!IsAuthenticRechainBreak(check) || !CryptographicOperations.FixedTimeEquals(previous, check.NewPredecessorHash)))
                    throw LinkRefusal(verdict, check.BreakSequence,
                        $"the chain does not match the re-chain marker at sequence {check.BreakSequence}: the log was altered "
                        + "outside a sanctioned write.", committedSummary());

                var workBudget = WorkBudget(options.MaxTransactionDuration, commitCostRatio);
                long rows = 0, rewritten = 0, lastRewritten = 0;
                var lastSequence = predecessor?.Sequence ?? 0;
                // The OLD stored hash of the last row this window re-hashed: the hash the next row still chains from. At a
                // break, the first row chains from the marker's old predecessor hash (checked above).
                var oldHashOfLast = pending?.OldPredecessorHash ?? previous;
                var next = cursor;
                var reachedHead = false;
                // Set when the prefetched rewrites ran out before the input did: the next row might be a rewrite that has
                // not been fetched yet, and fetching happens only off-lock, so the window ends before that row.
                var stoppedForFill = false;

                while (!stoppedForFill)
                {
                    var limit = (int)Math.Min(RollingRechainPageRows, options.MaxRowsPerTransaction - rows);
                    // Read ONE row past the page: when it is absent, this page ends at the head, so the transaction can
                    // finish the walk now instead of committing a break and paying an empty transaction to find the head.
                    var page = ReadChainPage(connection, transaction, next, limit + 1);
                    var pageReachesHead = page.Count <= limit;
                    if (!pageReachesHead)
                        page.RemoveAt(page.Count - 1);

                    foreach (var (storedFrame, storedHash) in page)
                    {
                        // A row with no chain hash refuses the window, which rolls back. An unkeyed log's pre-chain rows
                        // form a contiguous prefix, so they meet the first page of a walk, before anything commits.
                        if (storedHash is null)
                            throw UnchainedRowRefusal(verdict, storedFrame.Sequence, committedSummary);

                        if (applyRewrites && source.NeedsFill)
                        {
                            stoppedForFill = true;
                            break;
                        }

                        var frame = storedFrame;
                        if (applyRewrites && source.Peek() is { } rewrite)
                        {
                            if (rewrite.Sequence < frame.Sequence)
                                throw MissingRewriteTarget(rewrite.Sequence, committedSummary);

                            if (rewrite.Sequence == frame.Sequence)
                            {
                                // Re-encode exactly like RewritePayload: compress, then encrypt under the row's own key
                                // scope, labelled pair included (ADR-0103), so a rewrite can never move a labelled secret
                                // under a key its shred would not reach (plaintext redaction for a shredded scope). Only
                                // payload + codec change, so the event keeps its id, sequence, occurred_at, kind, and
                                // schema_version.
                                var rowScope = RowKeyScope(frame.StreamId, frame.StoredPayload, frame.PayloadCodec, frame.Sequence);
                                touchedScopes.Add(rowScope);
                                var (value, codec) = EncodeForRewrite(rewrite.NewPayload, rowScope, frame.PayloadCodec, transaction);
                                verdict.ThrowIfRefused(committedSummary);
                                UpdateStoredPayload(connection, transaction, frame.Sequence, value, codec);

                                // The chain frames the payload as stored: TEXT as its UTF-8 bytes, a BLOB raw (FrameFromRow).
                                frame = frame with
                                {
                                    StoredPayload = value as byte[] ?? Encoding.UTF8.GetBytes((string)value),
                                    PayloadCodec = codec,
                                };
                                source.Advance();
                                rewritten++;
                                lastRewritten = frame.Sequence;
                            }
                        }

                        var hash = ChainHash.Compute(_chainKey, previous, frame);
                        verdict.ThrowIfRefused(committedSummary);
                        // Verify, then sign: the row's stored hash must recompute from the old hash it chains from, over
                        // its stored bytes, or the window would sign an edit made outside the store. Constant-time, as
                        // the walk compares.
                        if (!CryptographicOperations.FixedTimeEquals(ChainHash.Compute(_chainKey, oldHashOfLast, storedFrame), storedHash))
                            throw LinkRefusal(verdict, storedFrame.Sequence, ChainHashMismatchMessage(storedFrame.Sequence), committedSummary());
                        using (var rehash = connection.CreateCommand())
                        {
                            rehash.Transaction = transaction;
                            rehash.CommandText = "UPDATE events SET chain_hash = $hash WHERE sequence = $seq;";
                            rehash.Parameters.AddWithValue("$hash", hash);
                            rehash.Parameters.AddWithValue("$seq", frame.Sequence);
                            rehash.ExecuteNonQuery();
                        }

                        oldHashOfLast = storedHash;
                        previous = hash;
                        lastSequence = frame.Sequence;
                        rows++;
                    }

                    AfterRewriteWindowPageForTests?.Invoke();

                    next = lastSequence + 1;
                    if (stoppedForFill)
                        break;

                    // Nothing can append meanwhile — this transaction holds the write lock — so "no row past the page" is
                    // final for this transaction.
                    if (pageReachesHead)
                    {
                        reachedHead = true;
                        break;
                    }

                    if (rows >= options.MaxRowsPerTransaction)
                        break;
                    if (workBudget != Timeout.InfiniteTimeSpan && Stopwatch.GetElapsedTime(started) >= workBudget)
                        break;
                }

                // A break with no row at or above it is an orphan (a sanctioned walk never commits one: the lookahead row
                // guarantees a row exists at the break it records). Refuse, as VerifyIntegrity reports it, rather than
                // silently "finishing" it.
                if (pending is { } orphan && rows == 0 && reachedHead)
                    throw LinkRefusal(verdict, orphan.BreakSequence,
                        $"the re-chain marker names sequence {orphan.BreakSequence}, beyond the log head: it was written "
                        + "outside a sanctioned re-chain.", committedSummary());

                // Any rewrite still unapplied names a sequence beyond the head: no such event. It is refused before the
                // configuration test, because no chain configuration makes that request valid.
                if (reachedHead && applyRewrites && source.Peek() is { } beyond)
                    throw MissingRewriteTarget(beyond.Sequence, committedSummary);

                if (reachedHead || rows > 0)
                    verdict.ThrowIfRefused(committedSummary);

                if (!reachedHead && rows == 0)
                {
                    // Nothing was walked (the window stopped for a prefetch at its first row): leave any break exactly as it
                    // stands and commit nothing of substance.
                }
                else if (reachedHead)
                {
                    // The walk reached the head: re-commit the head anchor (ADR-0025) from the actual head, and clear the
                    // break — the chain is whole again. An empty log anchors sequence 0 / genesis, as ReChainFrom does.
                    var head = ReadActualHead(connection, transaction);
                    UpsertChainHead(connection, transaction, head?.Sequence ?? 0, head?.ChainHash ?? ChainHash.Genesis);
                    DeleteRechainBreak(connection, transaction);
                    anchoredHead = head;
                }
                else if (CryptographicOperations.FixedTimeEquals(oldHashOfLast, previous))
                {
                    // The last re-hashed row kept its hash (every rewrite in this window stored identical bytes), so the
                    // suffix still chains correctly: no break to record.
                    DeleteRechainBreak(connection, transaction);
                }
                else
                {
                    UpsertRechainBreak(connection, transaction, next, oldHashOfLast, previous);
                }

                var workTime = Stopwatch.GetElapsedTime(started);
                transaction.Commit();
                var commitTime = Stopwatch.GetElapsedTime(started) - workTime;
                if (reachedHead)
                    RememberVerifiedHead(anchoredHead);

                return new RewriteWindowResult(
                    rows,
                    rewritten,
                    lastRewritten,
                    RechainedThroughSequence: lastSequence,
                    reachedHead,
                    // When a pending re-chain was finished without applying rewrites, the next window starts fresh.
                    NextCursor: applyRewrites ? next : 0,
                    workTime,
                    commitTime);
            }
            catch
            {
                // Disposing the transaction rolls it back, taking any scope key EncodeForRewrite minted with it; drop
                // those keys from the cache too, still under the write gate (see ForgetCachedDataKeys).
                ForgetCachedDataKeys(touchedScopes);
                throw;
            }
        });

    // The share of a transaction's hold budget its work phase may use, leaving room for the commit that follows: with a
    // commit expected to cost `commitCostRatio` × the work, work + commit fits the budget when work = budget / (1 + ratio).
    internal static TimeSpan WorkBudget(TimeSpan holdBudget, double commitCostRatio) =>
        holdBudget == Timeout.InfiniteTimeSpan
            ? Timeout.InfiniteTimeSpan
            : TimeSpan.FromTicks((long)(holdBudget.Ticks / (1 + commitCostRatio)));

    // The next commit-cost estimate after a window that worked for `work` and committed in `commit`. Pessimistic: it rises
    // at once to a slower commit and decays by a fifth of the gap per window, because commit time varies with sync
    // latency and an overrun hurts appenders while a slightly short window only costs a few extra transactions. Clamped
    // so one pathological commit cannot starve the walk; a window too short to time leaves the estimate as is.
    internal static double NextCommitCostRatio(double current, TimeSpan work, TimeSpan commit)
    {
        if (work <= MinTimableWork)
            return current;
        var observed = Math.Clamp(commit / work, MinCommitCostRatio, MaxCommitCostRatio);
        return Math.Max(observed, (current * (1 - CommitCostDecay)) + (observed * CommitCostDecay));
    }

    // The estimate a walk starts from: a first commit on a cold page cache costs about as much as the work before it.
    internal const double InitialCommitCostRatio = 1.0;

    // The bounds of one observed commit/work ratio: a commit is never treated as nearly free, nor as more than four times
    // the work, whatever a single window measured.
    private const double MinCommitCostRatio = 0.1;
    private const double MaxCommitCostRatio = 4.0;

    // The share of the gap to a cheaper observed commit that the estimate closes per window (a fifth).
    private const double CommitCostDecay = 0.2;

    // At or below this much work the timer's resolution makes commit/work meaningless, so the estimate is left unchanged.
    private static readonly TimeSpan MinTimableWork = TimeSpan.FromMilliseconds(1);

    // The refusal of a window that meets a row with no chain hash. On a keyed log every row carries one, so the row is a
    // damaged link, named as the walk names it. On an unkeyed log the window gives the pre-chain refusal: a bounded walk
    // adopts no row without a hash.
    private InvalidOperationException UnchainedRowRefusal(ChainVerdict verdict, long sequence, Func<string> committedSummary) =>
        _chainKey is not null
            ? LinkRefusal(verdict, sequence, UnchainedRowFailure(sequence, keyed: true), committedSummary())
            : PreChainRefusal(committedSummary);

    private static InvalidOperationException PreChainRefusal(Func<string> committedSummary) => new(
        "Cannot rewrite payloads with a bounded re-chain: the log still carries rows written before the hash chain "
        + "existed (ADR-0017). Adopt them into the chain with Maintenance.RechainLog() first, then retry. " + committedSummary());

    private static InvalidOperationException MissingRewriteTarget(long sequence, Func<string> committedSummary) => new(
        $"Cannot rewrite payloads: no event at sequence {sequence}. Nothing in the transaction that reached it was written. "
        + committedSummary());

    // One bounded ascending page of chain inputs from `fromSequence`: each row's frame (payload as stored) and its stored
    // chain hash (null for a pre-chain row). Buffered and the reader closed before any UPDATE runs, because the reader
    // and the UPDATEs share the writer connection (as in ReChainFrom).
    private static List<(ChainFrame Frame, byte[]? StoredHash)> ReadChainPage(
        SqliteConnection connection, SqliteTransaction transaction, long fromSequence, int limit)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            $"""
            SELECT {ChainedColumns}
            FROM events
            WHERE sequence >= $from
            ORDER BY sequence ASC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$from", fromSequence);
        cmd.Parameters.AddWithValue("$limit", limit);

        var page = new List<(ChainFrame, byte[]?)>(limit);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            page.Add((FrameFromRow(reader), reader.IsDBNull(11) ? null : reader.GetFieldValue<byte[]>(11)));
        return page;
    }

    // The newest row strictly below `beforeSequence` — its sequence and stored chain hash (null hash for a pre-chain
    // row) — or null when there is none. Enlisted in the caller's transaction or read snapshot.
    private static (long Sequence, byte[]? ChainHash)? ReadPredecessorRow(
        SqliteConnection connection, SqliteTransaction? transaction, long beforeSequence)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT sequence, chain_hash FROM events WHERE sequence < $before ORDER BY sequence DESC LIMIT 1;";
        cmd.Parameters.AddWithValue("$before", beforeSequence);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        return (reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<byte[]>(1));
    }

    // The in-progress break (ADR-0086), or null when no bounded re-chain is in progress (the normal state).
    internal static RechainBreak? ReadRechainBreak(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT break_sequence, old_predecessor_hash, new_predecessor_hash, marker FROM chain_rechain WHERE id = 1;";
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        // Every column is NOT NULL in the schema, so a NULL means the table was rebuilt outside the store: damage, which
        // the integrity walk reports and a maintenance call refuses on, rather than the reader's "data is NULL" error.
        for (var column = 0; column < reader.FieldCount; column++)
        {
            if (reader.IsDBNull(column))
                throw new InvalidDataException(
                    "The re-chain marker row (ADR-0086) holds a NULL value the store never writes: it was altered outside the store.");
        }

        return new RechainBreak(
            reader.GetInt64(0), reader.GetFieldValue<byte[]>(1), reader.GetFieldValue<byte[]>(2), reader.GetFieldValue<byte[]>(3));
    }

    // Whether a stored break carries an authentic marker under this store's chain mode/key.
    private bool IsAuthenticRechainBreak(RechainBreak pending) =>
        pending.OldPredecessorHash.Length == ChainHash.Length
        && pending.NewPredecessorHash.Length == ChainHash.Length
        && CryptographicOperations.FixedTimeEquals(
            ChainHash.ComputeRechainMarker(_chainKey, pending.BreakSequence, pending.OldPredecessorHash, pending.NewPredecessorHash),
            pending.Marker);

    // Commits the single break row (UPSERT on the one-row table). Must run in the same transaction as the re-hash that
    // created the break, so the marker and the rows it describes can never disagree after a commit.
    private void UpsertRechainBreak(
        SqliteConnection connection, SqliteTransaction transaction, long breakSequence, byte[] oldPredecessorHash, byte[] newPredecessorHash)
    {
        var marker = ChainHash.ComputeRechainMarker(_chainKey, breakSequence, oldPredecessorHash, newPredecessorHash);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            """
            INSERT INTO chain_rechain (id, break_sequence, old_predecessor_hash, new_predecessor_hash, marker)
            VALUES (1, $seq, $old, $new, $marker)
            ON CONFLICT (id) DO UPDATE SET
                break_sequence = $seq, old_predecessor_hash = $old, new_predecessor_hash = $new, marker = $marker;
            """;
        cmd.Parameters.AddWithValue("$seq", breakSequence);
        cmd.Parameters.AddWithValue("$old", oldPredecessorHash);
        cmd.Parameters.AddWithValue("$new", newPredecessorHash);
        cmd.Parameters.AddWithValue("$marker", marker);
        cmd.ExecuteNonQuery();
    }

    // Clears the break: the chain is whole. A no-op when none is recorded.
    private static void DeleteRechainBreak(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "DELETE FROM chain_rechain WHERE id = 1;";
        cmd.ExecuteNonQuery();
    }
}
