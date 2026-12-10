using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Metatron.Maintenance;
using Metatron.Security;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

// The tamper-evident chain (ADR-0017) and head anchor (ADR-0025) as seen by a reader: the integrity walk, the O(1)
// head check, and the single-transaction re-chain that sanctioned maintenance runs.
public sealed partial class SqliteEventStore
{
    /// <summary>
    /// Walks the tamper-evident chain (ADR-0017) over <paramref name="fromSequence"/>..<paramref name="toSequence"/>
    /// (inclusive; defaults to the whole log), recomputing every row's hash from its predecessor and the
    /// canonical row encoding, and reports the first divergence. Verification runs with this store's
    /// chain configuration: a keyed chain needs the same key to verify. On an unkeyed log, rows from before the chain
    /// existed (a contiguous null-hash prefix) are counted as pre-chain, not failed; on a keyed log every row carries a
    /// chain hash, so a row without one is the first divergence.
    /// <para><b>Keyed vs unkeyed result interpretation:</b> when this store was opened with a
    /// <c>chainKeyProvider</c> (HMAC-SHA256, the recommended posture), an <see cref="IntegrityReport.IsValid"/>
    /// <see langword="true"/> result means nobody without the key edited, deleted or cut off rows. A key holder
    /// can, so the result shows integrity, not authorship. When opened without a chain key (unkeyed SHA-256), a
    /// <see langword="true"/> result means the log holds no corruption and no edit made without recomputing the
    /// chain; anyone who can edit rows can also recompute the unkeyed hashes and pass this check. Use
    /// <c>chainKeyProvider</c> when edits by someone with access to the file must be detected.</para>
    /// <para>A whole-log walk (the default range — from the start, reaching the head) additionally checks
    /// the committed head anchor (ADR-0025): if the anchor row is missing from a non-empty log, or the recorded
    /// head sequence or its anchor no longer matches the actual head, the log's tail was truncated or altered
    /// and the walk fails — closing the gap that a backward chain alone cannot see (a shorter,
    /// internally-consistent tail). A ranged sub-walk that does not reach the head skips the
    /// anchor check; it asserts only the range's internal consistency.</para>
    /// <para><b>Incremental use (consumer watermarking):</b> a <paramref name="fromSequence"/> above 1
    /// verifies only [<paramref name="fromSequence"/>, <paramref name="toSequence"/>], trusting the prefix
    /// below it and anchoring on that predecessor's stored hash — an O(delta) forward check from a
    /// last-known-good watermark that catches any content rewrite at or after the watermark. Pair it with the
    /// O(1) <see cref="VerifyHead"/> for a cheap per-tick check; a full walk (<paramref name="fromSequence"/>
    /// &lt;= 1) stays the whole-history backstop that also re-checks the prefix and the tail anchor.</para>
    /// </summary>
    public IntegrityReport VerifyIntegrity(long fromSequence = 1, long toSequence = long.MaxValue) =>
        VerifyIntegrity(fromSequence, toSequence, CancellationToken.None);

    /// <summary>
    /// The cancellable form of <see cref="VerifyIntegrity(long, long)"/>: identical walk, report and single pinned read
    /// snapshot, but <paramref name="cancellationToken"/> is checked before every row and before the head-anchor check,
    /// so a long whole-log walk (for example a startup verification) can be abandoned promptly on shutdown.
    /// </summary>
    /// <param name="fromSequence">The first sequence to verify; <c>1</c> or less walks from the start of the log.</param>
    /// <param name="toSequence">The last sequence to verify, inclusive; <see cref="long.MaxValue"/> walks to the head.</param>
    /// <param name="cancellationToken">Cancels the walk between rows.</param>
    /// <returns>The integrity report for the range. A cancelled or disposed walk returns no report at all.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the walk finished. No partial
    /// report is produced, so a cancelled walk can never be mistaken for a pass or a failure.</exception>
    /// <exception cref="ObjectDisposedException">The store was disposed before or during the walk. Disposal waits for an
    /// in-progress walk to end, and the walk stops at its next row, so it never produces a verdict computed with key
    /// material that disposal has already zeroed.</exception>
    public IntegrityReport VerifyIntegrity(long fromSequence, long toSequence, CancellationToken cancellationToken) => ExecuteReadInSnapshot((connection, snapshot) =>
    {
        // ExecuteReadInSnapshot pins ONE WAL read snapshot for the whole walk (ADR-0046): the
        // predecessor probe, the row scan, the actual-head read, and the anchor read must all observe the same
        // point-in-time, or a concurrent append committing mid-walk would make the recorded head/anchor disagree
        // with the rows actually checked and produce a false truncation/divergence report on an intact log.
        // Every command/helper below is enlisted in `snapshot` so they share that one point-in-time.
        // A whole-log walk judges every row the table holds, from its lowest sequence: started at 1, it would take a row
        // below 1, a position the writer never assigns, as its seed and never judge it, though ReadById returns it.
        // A ranged walk above 1 still trusts the row below it.
        ChainLinkWalk walk;
        try
        {
            walk = WalkChainLinks(connection, snapshot, fromSequence <= 1 ? long.MinValue : fromSequence, toSequence, sequence =>
            {
                // Stop before judging this row if the caller cancelled or the store is being disposed. Throwing unwinds
                // the reader and the pinned snapshot, and it is the only safe outcome: after Dispose the chain key may
                // already be zeroed, and a row hashed with a zeroed key would be reported as tampering on an intact log.
                ThrowIfWalkMustStop(cancellationToken);
                OnVerifyIntegrityRow?.Invoke(sequence);
            });
        }
        catch (InvalidDataException damaged)
        {
            // A damaged marker row names no row, so the report carries the reason without a divergence sequence.
            return new IntegrityReport { IsValid = false, CheckedCount = 0, PreChainCount = 0, Failure = damaged.Message };
        }

        // Every failed walk reports the rows checked so far and the first divergent sequence.
        IntegrityReport Diverged(long sequence, string failure) => new()
        {
            IsValid = false,
            CheckedCount = walk.CheckedCount,
            PreChainCount = walk.PreChainCount,
            FirstDivergenceSequence = sequence,
            Failure = failure,
        };

        if (walk is { DivergentSequence: { } divergent, Failure: { } linkFailure })
            return Diverged(divergent, linkFailure);

        // Head-anchor check (ADR-0025) — only on a whole-log walk that reaches the true head. A ranged
        // sub-walk asserts just its internal consistency, so it must NOT fail on the head (e.g. verifying
        // the clean prefix below a known tamper). The anchor protects against tail truncation, which the
        // backward chain cannot: if the newest rows are dropped, the surviving 1..M chain still recomputes,
        // but the committed head still claims sequence N > M, with an anchor a non-key-holder cannot forge.
        ThrowIfWalkMustStop(cancellationToken); // the anchor check below also uses the chain key
        var head = ReadActualHead(connection, snapshot);
        var actualMax = head?.Sequence ?? 0;
        if (fromSequence <= 1 && toSequence >= actualMax)
        {
            // A dropped tail diverges at the first missing sequence; any other anchor failure, at the head itself.
            var verdict = CheckHeadAnchor(connection, snapshot, actualMax, head?.ChainHash ?? ChainHash.Genesis);
            if (verdict.Failure is { } failure)
                return Diverged(verdict.Status == HeadIntegrityStatus.TailTruncated ? actualMax + 1 : actualMax, failure);
        }

        return new IntegrityReport { IsValid = true, CheckedCount = walk.CheckedCount, PreChainCount = walk.PreChainCount };
    });

    // The outcome of WalkChainLinks: the rows it judged, the pre-chain rows among them, and, when a link does not verify,
    // the row it diverged at with the reason (both null when every link verified).
    private readonly record struct ChainLinkWalk(long CheckedCount, long PreChainCount, long? DivergentSequence, string? Failure);

    // The one link walk (ADR-0017), read by VerifyIntegrity and by every re-sign's check (RequireAuthenticRange): each row of
    // fromSequence..toSequence must recompute from its predecessor's stored hash. The walk is seeded by the stored hash of
    // the newest row below the range, or by genesis when there is none or it predates the chain. It stops at the first row
    // that does not verify. Reads only, in the caller's snapshot or write transaction; `beforeEachRow` runs with each row's
    // sequence before the row is judged. A damaged marker row throws InvalidDataException (ReadRechainBreak).
    // O(rows walked): one chain hash per row.
    private ChainLinkWalk WalkChainLinks(
        SqliteConnection connection, SqliteTransaction transaction, long fromSequence, long toSequence, Action<long>? beforeEachRow)
    {
        // The predecessor's stored hash anchors a ranged walk; genesis anchors a full one (also the
        // anchor right after a pre-chain prefix, matching how adoption and re-chaining write hashes).
        var predecessorRow = ReadPredecessorRow(connection, transaction, fromSequence);
        var previous = predecessorRow?.ChainHash ?? ChainHash.Genesis;

        // A bounded re-chain in progress (ADR-0086) leaves ONE authenticated break: the first row at or above its
        // break sequence chains from the recorded OLD predecessor hash instead of the stored hash of the row before it.
        // The walk steps across it only if the marker is authentic under this chain's mode/key AND its recorded new
        // predecessor hash equals what is actually stored below the break — so a forged, stale, or spliced marker is a
        // divergence, never a pass. The break applies only when the row before it lies below the break; a walk that
        // starts above it anchors on an old-chain predecessor that the suffix already chains from.
        var pendingBreak = ReadRechainBreak(connection, transaction);
        var breakAhead = pendingBreak is { } initialBreak && (predecessorRow?.Sequence ?? 0) < initialBreak.BreakSequence;

        long checkedCount = 0, preChain = 0;
        // A ranged walk that starts above a chained row is already past the pre-chain prefix, as the whole-log walk is
        // there, so a row with no hash in its range is judged as the whole-log walk judges it.
        var sawChained = predecessorRow?.ChainHash is not null;
        ChainLinkWalk Diverged(long sequence, string failure) => new(checkedCount, preChain, sequence, failure);

        // A damaged seed is tampering on the row below the range: report it there, before the primitive's length check
        // can surface it as a caller error.
        if (predecessorRow is { ChainHash: { } seed } && !IsWellFormedChainHash(seed))
            return Diverged(predecessorRow.Value.Sequence, DamagedChainHashMessage(predecessorRow.Value.Sequence, seed.Length));

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            $"""
            SELECT {ChainedColumns}
            FROM events
            WHERE sequence >= $from AND sequence <= $to
            ORDER BY sequence ASC;
            """;
        cmd.Parameters.AddWithValue("$from", fromSequence);
        cmd.Parameters.AddWithValue("$to", toSequence);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var sequence = reader.GetInt64(0);
            beforeEachRow?.Invoke(sequence);
            checkedCount++;

            if (reader.IsDBNull(11))
            {
                if (!IsLegalUnchainedRow(keyed: _chainKey is not null, afterChainedRow: sawChained))
                    return Diverged(sequence, UnchainedRowFailure(sequence, keyed: _chainKey is not null));

                preChain++;
                continue;
            }

            sawChained = true;
            var stored = reader.GetFieldValue<byte[]>(11);

            if (breakAhead && sequence >= pendingBreak!.Value.BreakSequence)
            {
                breakAhead = false;
                var crossing = pendingBreak.Value;
                if (!IsAuthenticRechainBreak(crossing)
                    || !CryptographicOperations.FixedTimeEquals(previous, crossing.NewPredecessorHash))
                    return Diverged(sequence,
                        $"Re-chain marker at sequence {crossing.BreakSequence} does not match the log: it failed "
                        + "authentication or its recorded predecessor differs from the stored chain; the rows or "
                        + "the marker were altered outside a sanctioned re-chain.");

                previous = crossing.OldPredecessorHash;
            }

            if (!TryFrameFromRow(reader, out var frame))
                return Diverged(sequence, DamagedRowMessage(sequence));

            // Constant-time compare of the recomputed vs stored MAC: this is the integrity oracle, so do
            // not early-out on the first differing byte (crypto hygiene; behavior is identical to an
            // equality check — a mismatch still fails — only the timing side-channel is removed).
            if (!CryptographicOperations.FixedTimeEquals(ChainHash.Compute(_chainKey, previous, frame), stored))
                return Diverged(sequence, ChainHashMismatchMessage(sequence));

            previous = stored;
        }

        // A walk that reached the head without meeting the break found an orphan marker (its break names no row). A
        // bounded re-chain never commits one — reaching the head removes it — so it is an out-of-band write.
        if (breakAhead && pendingBreak is { } orphan)
        {
            var actualMax = ReadActualHead(connection, transaction)?.Sequence ?? 0;
            if (toSequence >= actualMax)
                return Diverged(orphan.BreakSequence,
                    $"Re-chain marker names sequence {orphan.BreakSequence}, beyond the log head {actualMax}: "
                    + "it was written outside a sanctioned re-chain.");
        }

        return new ChainLinkWalk(checkedCount, preChain, DivergentSequence: null, Failure: null);
    }

    // Whether a row with no chain hash is a legal pre-chain row: only on an unkeyed log, and only in the contiguous prefix
    // before the first chained row. A keyed store signs every row it writes, so on a keyed log such a row was written
    // outside the store; a hole after chained rows is the silent tampering the chain exists to expose. The one rule the
    // store's walk and the inspector's walk read.
    internal static bool IsLegalUnchainedRow(bool keyed, bool afterChainedRow) => !keyed && !afterChainedRow;

    // The failure of a row with no chain hash that IsLegalUnchainedRow refuses.
    internal static string UnchainedRowFailure(long sequence, bool keyed) =>
        keyed
            ? $"Row {sequence} has no chain hash, and every row of a keyed log carries one: it was written outside the store, "
              + $"or before the chain existed. Maintenance.{nameof(ICompactionMaintenance.RechainLog)} signs the log as it stands."
            : $"Row {sequence} has no chain hash but follows chained rows.";

    private static string ChainHashMismatchMessage(long sequence) =>
        $"Chain hash mismatch at sequence {sequence}: the row (or its predecessor link) was altered outside a sanctioned append.";

    /// <summary>
    /// O(1) head-anchor integrity check (Metatron ADR-0025): reads only the committed head row and the head
    /// anchor — never walking the chain — and confirms the anchor still names the actual head (its sequence
    /// and a MAC a non-key-holder cannot forge). Catches a truncated or rewritten tail and a regressed head
    /// in constant time. Read-only — performs no writes.
    /// </summary>
    /// <remarks>
    /// The cheap per-tick companion to <see cref="VerifyIntegrity(long, long)"/>: pair it with an incremental
    /// <c>VerifyIntegrity(watermark + 1)</c> forward walk from a last-known-good watermark to also catch a
    /// content rewrite of any row at or after that watermark, without a whole-log walk. The boundary: a
    /// retroactive edit to a row below the watermark is caught only by a full <see cref="VerifyIntegrity(long, long)"/>.
    /// <see cref="HeadVerification.HeadSequence"/> + <see cref="HeadVerification.HeadChainHash"/> are exactly
    /// that watermark, to record after a clean verify.
    /// </remarks>
    /// <returns>The head's position and chain hash, and the fault when the head is not intact.</returns>
    public HeadVerification VerifyHead() => ExecuteReadInSnapshot((connection, snapshot) =>
    {
        // ONE pinned WAL snapshot so the head row and the anchor row are read at the same point-in-time
        // (ADR-0046): a concurrent append committing between the two reads would otherwise make an intact,
        // freshly-extended head look truncated against a not-yet-re-read anchor.
        var head = ReadActualHead(connection, snapshot);
        var actualMax = head?.Sequence ?? 0;
        var headHash = head?.ChainHash ?? ChainHash.Genesis;
        var verdict = CheckHeadAnchor(connection, snapshot, actualMax, headHash);

        return verdict.Failure is null
            ? new HeadVerification
            {
                Status = verdict.Status,
                HeadSequence = actualMax,
                HeadChainHash = actualMax == 0 ? null : headHash,
            }
            : new HeadVerification
            {
                Status = verdict.Status,
                HeadSequence = actualMax,
                HeadChainHash = headHash,
                Failure = verdict.Failure,
            };
    });

    // The outcome of comparing the committed head anchor with the actual head: a status, and a failure message
    // exactly when the head is not intact.
    private readonly record struct HeadAnchorVerdict(HeadIntegrityStatus Status, string? Failure);

    // Compares the committed head-anchor row (ADR-0025) with the actual head (actualMax and its stored chain hash,
    // genesis for an empty log or a pre-chain head), reading the anchor in the caller's snapshot or write transaction.
    // Shared by the whole-log walk, VerifyHead and a chain write's head-anchor test (TestHeadAnchor), so all three
    // judge the head by one rule.
    private HeadAnchorVerdict CheckHeadAnchor(SqliteConnection connection, SqliteTransaction snapshot, long actualMax, byte[] headHash)
    {
        (long Sequence, byte[] Anchor)? anchorRow;
        try
        {
            anchorRow = ReadHeadAnchorRow(connection, snapshot);
        }
        catch (InvalidDataException damaged)
        {
            return new HeadAnchorVerdict(HeadIntegrityStatus.AnchorMismatch, damaged.Message);
        }

        if (anchorRow is not { } anchor)
        {
            // No anchor row. An empty log legitimately carries none (nothing to protect), so it is vacuously intact.
            // A non-empty log with no anchor cannot rule out a cut tail, so it is a distinct, never-OK state the caller
            // must treat as unknown, not green.
            return actualMax == 0
                ? new HeadAnchorVerdict(HeadIntegrityStatus.Empty, Failure: null)
                : new HeadAnchorVerdict(HeadIntegrityStatus.NoAnchor, MissingHeadAnchorFault(actualMax));
        }

        // Recompute the anchor from the actual head and constant-time compare both the sequence and the MAC
        // (crypto hygiene — no early-out on the first differing byte). actualMax < anchor.Sequence => the newest
        // rows were dropped (tail truncation, incl. a full truncation to empty where the row still records the
        // old head); actualMax > anchor.Sequence => the anchor was rolled back; a head rewrite => a MAC mismatch.
        // A stored head hash of the wrong length can only come from a write outside the store, so it is a
        // rewritten head too; checking the length first keeps it a reported mismatch rather than an exception.
        var anchorMatches = headHash.Length == ChainHash.Length
            && CryptographicOperations.FixedTimeEquals(ChainHash.ComputeHeadAnchor(_chainKey, actualMax, headHash), anchor.Anchor);
        if (actualMax < anchor.Sequence)
        {
            return new HeadAnchorVerdict(
                HeadIntegrityStatus.TailTruncated,
                $"Log head was truncated or altered: recorded head sequence {anchor.Sequence}, found {actualMax}: "
                + "the newest events were dropped or the head was rewritten outside a sanctioned append.");
        }

        // One sentence per fault: the sequences decide which one holds.
        if (actualMax > anchor.Sequence)
        {
            return new HeadAnchorVerdict(
                HeadIntegrityStatus.AnchorMismatch,
                $"Log head anchor is behind the log: recorded head sequence {anchor.Sequence}, found {actualMax}. The anchor "
                + "was rolled back, or events were written outside a sanctioned append.");
        }

        if (!anchorMatches)
        {
            return new HeadAnchorVerdict(
                HeadIntegrityStatus.AnchorMismatch,
                $"Log head anchor does not match the head row at sequence {actualMax}: the head row or the anchor was "
                + "rewritten outside a sanctioned append, or the log was anchored under a different chain key or mode.");
        }

        return new HeadAnchorVerdict(actualMax == 0 ? HeadIntegrityStatus.Empty : HeadIntegrityStatus.Intact, Failure: null);
    }

    // The sentence for a non-empty log with no head anchor, read by the store's head checks and by the inspector.
    internal static string MissingHeadAnchorFault(long headSequence) =>
        $"Head anchor missing on a non-empty log (head sequence {headSequence}): the log "
        + "predates the head anchor, or its anchor was deleted outside the store, so a truncated tail cannot be ruled out. "
        + $"Maintenance.{nameof(ICompactionMaintenance.RechainLog)} anchors the log as it stands and signs every row again "
        + "under the chain configuration of the store that runs it: to keep a keyed log's protection, run it from a store "
        + "opened with the chain key of the writer that signed the log.";

    /// <summary>
    /// The stored chain hash (Metatron ADR-0017) of the row at <paramref name="sequence"/>, or null when no
    /// such row exists or it predates the chain. O(1) point lookup on the sequence primary key, read-only.
    /// The 32-byte value is a consumer's verification-watermark currency: pair (sequence, hash) and, after a
    /// clean verify, use it to cheaply detect a changed head or to drive an incremental
    /// <see cref="VerifyIntegrity(long, long)"/> forward from that sequence. A defensive copy is returned, never the
    /// store's buffer.
    /// </summary>
    /// <param name="sequence">The 1-based log position to read the chain hash of.</param>
    /// <returns>The 32-byte stored chain hash, or null when the row is absent or predates the chain.</returns>
    public byte[]? ChainHashAt(long sequence) => ExecuteRead(connection =>
    {
        using var cmd = connection.CreateCommand();
        // O(1) point lookup on the sequence PK; chain_hash is NULL for a pre-ADR-0017 (pre-adoption) row.
        cmd.CommandText = "SELECT chain_hash FROM events WHERE sequence = $seq;";
        cmd.Parameters.AddWithValue("$seq", sequence);
        using var reader = cmd.ExecuteReader();
        return reader.Read() && !reader.IsDBNull(0) ? reader.GetFieldValue<byte[]>(0) : null;
    });

    // Builds the canonical chain frame from a raw row selecting ChainedColumns (the envelope columns in order):
    // the payload is framed as stored (TEXT → UTF-8 bytes, BLOB → raw) — never decoded (ADR-0017).
    // The store only ever writes a chain hash of exactly ChainHash.Length bytes (ADR-0017), so a stored hash of any other
    // length was written from outside the store: it is tampering, never a caller's mistake. A verifier reports it as a
    // divergence at that row; a write that would chain off it refuses with the row named (RequireWellFormedSeed).
    private static bool IsWellFormedChainHash(byte[] hash) => hash.Length == ChainHash.Length;

    private static string DamagedChainHashMessage(long sequence, int length) =>
        $"The chain hash stored at sequence {sequence} is {length} bytes, not {ChainHash.Length}: the row was altered outside a sanctioned append.";

    // The stored hash a write chains from (the head for an append, the row below the suffix for a re-chain). Extending a
    // damaged chain would bless the tampering under fresh hashes, so the write is refused instead.
    private static byte[] RequireWellFormedSeed(long sequence, byte[] hash) =>
        IsWellFormedChainHash(hash)
            ? hash
            : throw new InvalidOperationException(
                $"{DamagedChainHashMessage(sequence, hash.Length)} The store will not extend a damaged chain; VerifyIntegrity reports the same row.");

    // Reads a row's chain frame, or reports the row damaged. The store writes every column NOT NULL and with the types
    // below, but SQLite does not enforce a column's type, so an edit outside the store can leave a NULL (the reader
    // throws InvalidOperationException) or an integer too large for its field (OverflowException). Both mean the row
    // was altered outside a sanctioned append: the walk reports it as a divergence at that row rather than letting the
    // tamper check itself throw. A value of another type is coerced by the reader, changes the frame, and fails the
    // hash comparison like any other edit.
    private static bool TryFrameFromRow(SqliteDataReader reader, [NotNullWhen(true)] out ChainFrame? frame)
    {
        try
        {
            frame = FrameFromRow(reader);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or OverflowException)
        {
            frame = null;
            return false;
        }
    }

    private static string DamagedRowMessage(long sequence) =>
        $"The row at sequence {sequence} holds a NULL or out-of-range value the store never writes: it was altered outside a sanctioned append.";

    private static ChainFrame FrameFromRow(SqliteDataReader reader) => new()
    {
        Sequence = reader.GetInt64(0),
        Id = reader.GetString(1),
        OccurredAtText = reader.GetString(2),
        StreamId = reader.GetString(3),
        Kind = reader.GetString(4),
        StoredPayload = reader.GetValue(5) is byte[] blob ? blob : Encoding.UTF8.GetBytes(reader.GetString(5)),
        SchemaVersion = reader.GetInt32(6),
        PayloadCodec = reader.GetInt64(7),
        CorrelationId = reader.IsDBNull(8) ? null : reader.GetString(8),
        CausationId = reader.IsDBNull(9) ? null : reader.GetString(9),
        Metadata = reader.IsDBNull(10) ? null : reader.GetString(10),
    };

    // Test-only seam: invoked once inside ReChainFrom after the committed rows are read but before they are written
    // back. A test sets it to commit a concurrent append from another connection in that exact window, proving
    // sanctioned maintenance takes SQLite's write lock up front (`BEGIN IMMEDIATE`). Null in production: a single
    // null-check on the maintenance-only re-chain path (never the append hot path). Mirrors the
    // SqliteDatabaseOptions.NetworkProbeForTests seam idiom.
    internal Action? AfterReChainReadForTests { get; set; }

    // The capability a re-sign needs (ReChainFrom): the first sequence whose chain hash it may recompute. The constructor
    // is private, and a containing type cannot call it, so a range comes only from Verify, after the walk verified every
    // stored link the caller's write keeps, or from WholeLogAsStored, RechainLog's explicit acceptance of the log as it
    // stands. A class, so no default value stands in for either.
    internal sealed class ReSignRange
    {
        private ReSignRange(long fromSequence) => FromSequence = fromSequence;

        internal long FromSequence { get; }

        internal static ReSignRange WholeLogAsStored { get; } = new(0);

        // The body of RequireAuthenticRange, here because only this type may call the private constructor.
        internal static ReSignRange Verify(
            SqliteEventStore store, SqliteConnection connection, SqliteTransaction transaction,
            long reSignFrom, long keepFrom, ChainVerdict verdict, Func<string>? committedSummary)
        {
            // A bounded re-chain in progress (ADR-0086) leaves every row from its break up on its old hash, so a re-sign
            // starts no higher than the break, and the walk meets the marker before ReChainFrom deletes it.
            var start = ReadRechainBreak(connection, transaction) is { } pending
                ? Math.Min(reSignFrom, pending.BreakSequence)
                : reSignFrom;
            var verifyFrom = Math.Max(start, keepFrom);
            if (ReadPredecessorRow(connection, transaction, verifyFrom) is { ChainHash: { } seed } seedRow)
                RequireWellFormedSeed(seedRow.Sequence, seed);
            verdict.ThrowIfRefused(committedSummary);

            var walk = store.WalkChainLinks(connection, transaction, verifyFrom, long.MaxValue, beforeEachRow: null);
            if (walk is { DivergentSequence: { } divergent, Failure: { } failure })
                throw store.LinkRefusal(verdict, divergent, failure, committedSummary?.Invoke());
            return new ReSignRange(start);
        }
    }

    // Verifies the stored links a re-sign keeps and returns the range it may re-sign, inside the caller's IMMEDIATE
    // transaction and before its first write. The range starts at reSignFrom, or lower at the break of a bounded re-chain
    // in progress. The walk runs from that start, or from keepFrom when the caller's write erases the rows below keepFrom,
    // to the head, seeded by the stored hash of the row below it. Refusals, in order: a damaged seed (RequireWellFormedSeed),
    // the configuration and head-anchor test (`verdict`), then a link that does not verify (StoreChainMismatchException
    // naming the row). Writes nothing.
    internal ReSignRange RequireAuthenticRange(
        SqliteConnection connection, SqliteTransaction transaction, long reSignFrom, long keepFrom, ChainVerdict verdict,
        Func<string>? committedSummary) =>
        ReSignRange.Verify(this, connection, transaction, reSignFrom, keepFrom, verdict, committedSummary);

    // The refusal of a re-sign over a stored link that does not verify; NewestSequence is the committed head the verdict
    // read, and the message names the row.
    private StoreChainMismatchException LinkRefusal(ChainVerdict verdict, long divergentSequence, string walkFailure, string? committedSummary) =>
        new(DataSource, verdict.Head?.Sequence ?? 0, divergentSequence, walkFailure, committedSummary);

    // Recomputes chain hashes for every row from range.FromSequence up (ADR-0017 maintenance
    // re-anchor): sanctioned mutations (payload rewrite, truncation) legitimately change stored bytes,
    // so the affected suffix is re-chained inside the same transaction as the mutation. Must be called
    // under the write gate. Rows are buffered (sequence, hash) — ~40 bytes each — because the reader and
    // the UPDATEs share one connection. Returns the head it anchored, or null when the log is empty.
    internal (long Sequence, byte[] ChainHash)? ReChainFrom(SqliteConnection connection, SqliteTransaction transaction, ReSignRange range)
    {
        // A bounded re-chain left in progress (ADR-0086) is folded: the range starts no higher than its break, so this
        // re-chain recomputes the whole affected suffix and the marker goes with it, in the same transaction.
        DeleteRechainBreak(connection, transaction);

        // The newest row below the suffix anchors it: its stored hash, or genesis when there is none or it predates
        // the chain.
        var previous = ReadPredecessorRow(connection, transaction, range.FromSequence)?.ChainHash ?? ChainHash.Genesis;

        var rechained = new List<(long Sequence, byte[] Hash)>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText =
                $"""
                SELECT {ChainedColumns}
                FROM events
                WHERE sequence >= $from
                ORDER BY sequence ASC;
                """;
            cmd.Parameters.AddWithValue("$from", range.FromSequence);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!TryFrameFromRow(reader, out var frame))
                    throw new InvalidOperationException(
                        $"{DamagedRowMessage(reader.GetInt64(0))} The store will not re-chain over a damaged row; VerifyIntegrity reports the same row.");

                var hash = ChainHash.Compute(_chainKey, previous, frame);
                rechained.Add((reader.GetInt64(0), hash));
                previous = hash;
            }
        }

        // No-op in production. A test commits a concurrent append on another connection here — after the committed
        // rows were read, before they are written back — to prove this re-chain holds SQLite's write lock from
        // `BEGIN IMMEDIATE`; a `DEFERRED` begin would fail SQLITE_BUSY_SNAPSHOT on the first `UPDATE` below once that
        // append commits under the read snapshot.
        AfterReChainReadForTests?.Invoke();

        foreach (var (sequence, hash) in rechained)
        {
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE events SET chain_hash = $hash WHERE sequence = $seq;";
            update.Parameters.AddWithValue("$hash", hash);
            update.Parameters.AddWithValue("$seq", sequence);
            update.ExecuteNonQuery();
        }

        // Re-commit the head anchor (ADR-0025) in the same transaction as the re-chain: every sanctioned
        // op that funnels through here can move the head sequence and/or its hash —
        //   • RewritePayload re-chains from the rewritten row forward → the head row's hash changes;
        //   • RechainLog recomputes the whole chain under the (possibly new) mode/key → the head hash changes;
        //   • TruncateBelow removes a prefix then re-chains from genesis → the head sequence is unchanged
        //     but its hash changes (it now chains from genesis), and a full truncation empties the log.
        // Anchoring from the actual head keeps a false tamper-positive from ever following maintenance. When the
        // re-chain reached the head, its last hash is the new head hash; when the suffix was empty (e.g. a full
        // truncation) the predecessor anchor is the head. An empty log records head sequence 0 / genesis, matching
        // how verification reads an empty events table.
        var headHash = rechained.Count > 0 ? rechained[^1].Hash : previous;
        var head = ReadActualHead(connection, transaction);
        if (head is { } actual)
        {
            UpsertChainHead(connection, transaction, actual.Sequence, headHash);
            return (actual.Sequence, headHash);
        }

        UpsertChainHead(connection, transaction, headSequence: 0, ChainHash.Genesis);
        return null;
    }

    // The integrity walk's per-row stop check: caller cancellation first, then disposal (see _activeReads).
    private void ThrowIfWalkMustStop(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    // Test seam, never set in production: invoked with each row's sequence at the top of the integrity walk's row
    // loop, before the row is judged. It lets a test dispose the store at an exact row, deterministically, to prove a
    // disposal during a walk can never yield a verdict computed with zeroed key material.
    internal Action<long>? OnVerifyIntegrityRow { get; set; }
}
