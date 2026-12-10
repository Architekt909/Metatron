using System.Security.Cryptography;
using Metatron.Security;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

// The tests a chain write passes before it commits: under this store's chain key or mode, the newest link of the committed
// log, or the link below it, must recompute (the configuration test), and the head anchor must name the committed head
// (the head-anchor test, ADR-0025). Kept in its own file: the verdict, the link it weighs, the anchor it compares and the
// memo of the last head this store verified are one nameable job.
public sealed partial class SqliteEventStore
{
    // The newest links the verdict weighs. One damaged row breaks its own link and its successor's, so a row damaged
    // at the head alone leaves the link below it whole and the write goes on; a log written under another
    // configuration fails them all.
    internal const int ConfigurationEvidenceLinks = 2;

    // The last head (sequence, stored chain hash) this store verified under its configuration, or committed itself.
    // Read and written only under _writeGate. It skips the configuration test, never the head-anchor test, and never
    // decides a seed. A head another writer moved, re-chained or rewrote differs from it, so the full test runs again; a
    // head put back on it by a deleted tail matches it, and the head-anchor test refuses that write.
    private (long Sequence, byte[] ChainHash)? _verifiedHead;

    // The outcome of ReadChainVerdict: the committed head it read (null for an empty log), and, when the write must be
    // refused, the newest sequence and, for a head-anchor refusal, the anchor's
    // failure sentence. ThrowIfRefused throws at the point the caller chooses, after its own earlier refusals.
    internal readonly struct ChainVerdict
    {
        private readonly string? _storePath;
        private readonly long _refusedAt;
        private readonly string? _headAnchorFault;

        internal ChainVerdict((long Sequence, byte[] ChainHash)? head) => Head = head;

        // The configuration refusal: neither weighed link recomputes.
        internal ChainVerdict((long Sequence, byte[] ChainHash) head, string storePath)
        {
            Head = head;
            _storePath = storePath;
            _refusedAt = head.Sequence;
        }

        // The head-anchor refusal: the anchor row does not name `head` (null for an empty log).
        internal ChainVerdict((long Sequence, byte[] ChainHash)? head, string storePath, string headAnchorFault)
        {
            Head = head;
            _storePath = storePath;
            _refusedAt = head?.Sequence ?? 0;
            _headAnchorFault = headAnchorFault;
        }

        // The committed head read under the write lock; a pre-chain head reads as genesis (ReadActualHead).
        internal (long Sequence, byte[] ChainHash)? Head { get; }

        // `committedSummary`, when given, says what the call had committed before this transaction.
        internal void ThrowIfRefused(Func<string>? committedSummary = null)
        {
            if (_storePath is null)
                return;
            throw _headAnchorFault is null
                ? new StoreChainMismatchException(_storePath, _refusedAt, committedSummary?.Invoke())
                : new StoreChainMismatchException(_storePath, _refusedAt, _headAnchorFault, committedSummary?.Invoke());
        }
    }

    // Reads the committed head inside the caller's IMMEDIATE transaction and decides whether a write that extends the
    // stored chain may commit under this store's configuration (RechainLog, the deliberate switch, reads no verdict).
    // Order: an empty log, a head the memo holds, or a pre-chain head (NULL hash) over no chained row passes the
    // configuration test; otherwise the newest links are recomputed from the head down, and the first that recomputes
    // passes it. None recomputing, or no further link, refuses. A write that passes then takes the head-anchor test
    // (TestHeadAnchor), which a memo hit does not skip, so a configuration refusal is reported first. Cost: on a memo
    // hit, one point query for the head, one point query on chain_head and, when the anchor row exists, one
    // ChainHash.ComputeHeadAnchor; on a miss, also the marker read, two point queries per link weighed and one chain
    // hash over that row's stored bytes.
    internal ChainVerdict ReadChainVerdict(SqliteConnection connection, SqliteTransaction transaction)
    {
        var head = ReadActualHead(connection, transaction);
        if (head is not { } actual)
            return TestHeadAnchor(connection, transaction, head);

        if (_verifiedHead is { } known
            && known.Sequence == actual.Sequence
            && CryptographicOperations.FixedTimeEquals(known.ChainHash, actual.ChainHash))
            return TestHeadAnchor(connection, transaction, head);

        // A damaged marker row names no break; the walk and the rewrite path report it, and here every link is weighed
        // as if there were none.
        RechainBreak? pendingBreak;
        try
        {
            pendingBreak = ReadRechainBreak(connection, transaction);
        }
        catch (InvalidDataException)
        {
            pendingBreak = null;
        }

        // The bound is inclusive, so the first pass reads the head itself, even at long.MaxValue.
        var atOrBelow = long.MaxValue;
        var preChainHead = false;
        for (var link = 0; link < ConfigurationEvidenceLinks; link++)
        {
            // The link's row: the head first, then the newest row below the last one weighed.
            var row = ReadChainedRowAtOrBelow(connection, transaction, atOrBelow);
            if (row is not { StoredHash: not null } weighed)
            {
                // A pre-chain head over rows that predate the chain too, or over none, is a legacy log: a write over it
                // seeds from genesis as today. A pre-chain head over a chained row counts as a failed link, so the row
                // below decides. Below a chained head, a missing or pre-chain row leaves no further link.
                if (preChainHead)
                    return TestHeadAnchor(connection, transaction, head);
                if (link == 0 && row is { } unchained)
                {
                    preChainHead = true;
                    atOrBelow = unchained.Sequence - 1;
                    continue;
                }

                break;
            }

            if (LinkRecomputes(connection, transaction, weighed, pendingBreak))
            {
                if (link == 0)
                    _verifiedHead = actual;
                return TestHeadAnchor(connection, transaction, head);
            }

            atOrBelow = weighed.Sequence - 1;
        }

        return new ChainVerdict(actual, DataSource);
    }

    // The head-anchor test of a write that passed the configuration test (ADR-0025): the anchor row must name `head`, the
    // committed head (genesis for an empty log or a pre-chain head), by sequence and by MAC, exactly as VerifyHead judges
    // it (CheckHeadAnchor), so a write never re-anchors over a dropped tail, a rolled-back or rewritten anchor, a
    // damaged anchor row, or a non-empty log whose anchor row is missing, and the refusal carries VerifyHead's own
    // sentence. An empty log passes with no anchor row or with the sequence-0 anchor a full truncation records, so its
    // first write anchors it; an empty log whose anchor records a higher sequence lost every event and is refused. An
    // unkeyed legacy log gets its anchor at construction (SeedLegacyHeadAnchor), before any write runs this test; a keyed
    // one gets none, so its writes are refused until Maintenance.RechainLog anchors it.
    private ChainVerdict TestHeadAnchor(
        SqliteConnection connection, SqliteTransaction transaction, (long Sequence, byte[] ChainHash)? head)
    {
        var anchor = CheckHeadAnchor(connection, transaction, head?.Sequence ?? 0, head?.ChainHash ?? ChainHash.Genesis);
        return anchor.Failure is { } fault
            ? new ChainVerdict(head, DataSource, fault)
            : new ChainVerdict(head);
    }

    // Records the head a write of this store committed, after its commit, so the next write skips the recompute while no
    // other writer moves the head. Called under _writeGate. An empty log leaves nothing to remember.
    internal void RememberVerifiedHead((long Sequence, byte[] ChainHash)? committedHead) => _verifiedHead = committedHead;

    // One row as a link: its sequence, its chain frame (null when a column holds a value the store never writes) and its
    // stored chain hash (null for a pre-chain row).
    private readonly record struct ChainedRow(long Sequence, ChainFrame? Frame, byte[]? StoredHash);

    // The newest row at or below `atOrBelow`, with the columns its link is computed over, or null when there is none.
    // One row at most: ORDER BY the sequence primary key DESC with LIMIT 1 reads the index backwards from the bound.
    private static ChainedRow? ReadChainedRowAtOrBelow(SqliteConnection connection, SqliteTransaction transaction, long atOrBelow)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"SELECT {ChainedColumns} FROM events WHERE sequence <= $atOrBelow ORDER BY sequence DESC LIMIT 1;";
        cmd.Parameters.AddWithValue("$atOrBelow", atOrBelow);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        var stored = reader.IsDBNull(11) ? null : reader.GetFieldValue<byte[]>(11);
        return new ChainedRow(reader.GetInt64(0), TryFrameFromRow(reader, out var frame) ? frame : null, stored);
    }

    // Whether `row`'s stored hash recomputes under this store's configuration from its predecessor: the stored hash of the
    // newest row below it, or genesis when there is none or it predates the chain (as the walk anchors). A row at the
    // break of a pending bounded re-chain (ADR-0086) chains from the marker's old predecessor instead, accepted only when
    // the marker is authentic under this configuration and its new predecessor equals the stored one, the walk's rule
    // (VerifyIntegrity). A predecessor or stored hash of the wrong length, or an unreadable row, does not recompute.
    private bool LinkRecomputes(SqliteConnection connection, SqliteTransaction transaction, ChainedRow row, RechainBreak? pendingBreak)
    {
        if (row is not { Frame: { } frame, StoredHash: { } stored })
            return false;

        var predecessorRow = ReadPredecessorRow(connection, transaction, row.Sequence);
        var predecessor = predecessorRow?.ChainHash ?? ChainHash.Genesis;

        // The break applies to the first row at or above it whose predecessor lies below it.
        if (pendingBreak is { } crossing
            && (predecessorRow?.Sequence ?? 0) < crossing.BreakSequence
            && crossing.BreakSequence <= row.Sequence)
        {
            if (!IsAuthenticRechainBreak(crossing)
                || !CryptographicOperations.FixedTimeEquals(predecessor, crossing.NewPredecessorHash))
                return false;
            predecessor = crossing.OldPredecessorHash;
        }

        if (!IsWellFormedChainHash(predecessor))
            return false;

        // Constant-time compare of the recomputed and stored MAC, as the walk does.
        return CryptographicOperations.FixedTimeEquals(ChainHash.Compute(_chainKey, predecessor, frame), stored);
    }
}
