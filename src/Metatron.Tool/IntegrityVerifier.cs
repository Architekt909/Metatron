using System.Globalization;
using System.Security.Cryptography;
using Metatron.Security;
using Metatron.Sqlite;
using Microsoft.Data.Sqlite;

namespace Metatron.Tool;

/// <summary>
/// The inspector's integrity checks, over raw SQL so the tool never constructs <c>SqliteEventStore</c> (whose
/// constructor runs migrations — a write): the ADR-0017 chain walk, the ADR-0086 re-chain marker, and the
/// ADR-0025 head anchor, both as the O(1) <c>verify --head</c> verdict (ADR-0052) and as part of a full verify.
/// Each check reads under one pinned deferred snapshot, so a concurrent append cannot make two of its reads
/// disagree; disposing the snapshot rolls it back, so nothing is ever written.
/// </summary>
internal static class IntegrityVerifier
{
    /// <summary>
    /// The outcome of the chain walk. <see cref="HashedRows"/> is true when a row carries a chain hash: one the walk
    /// reached, so a log whose first chained row fails still counts as having a chain, or, when the walk stops at an
    /// unsigned row before any chained one, any row of the log. <see cref="FailureDependsOnKey"/>
    /// marks a failure that is a recomputed hash disagreeing with a stored one: under another key it could be a match,
    /// so it proves damage only once the key is known to be the writer's (see <see cref="ChainKeyEvidence"/>).
    /// </summary>
    internal readonly record struct ChainWalk(
        bool HasChain,
        bool HashedRows,
        long Chained,
        long PreChain,
        long? FirstDivergence,
        string? Failure,
        bool FailureDependsOnKey);

    /// <summary>
    /// Walks the ADR-0017 tamper-evident chain over the whole log, recomputing each row's hash from raw
    /// stored bytes (same canonical framing as the writer). Returns HasChain=false for pre-0.14 schemas.
    /// A keyed chain verifies only with the same key the writer used. A bounded re-chain in progress (ADR-0086)
    /// leaves one authenticated break, which the walk steps across exactly as the store's VerifyIntegrity does. A row
    /// with no chain hash is judged by the store's own rule (<c>SqliteEventStore.IsLegalUnchainedRow</c>): with a chain
    /// key given it is never legal.
    /// </summary>
    internal static ChainWalk VerifyChain(SqliteConnection connection, SqliteTransaction snapshot, byte[]? chainKey)
    {
        // The marker read and the row walk read the caller's one snapshot, so a writer committing a re-chain window
        // between them cannot make a consistent log read as broken.
        var pendingBreak = ReadRechainBreak(connection, snapshot);

        using var cmd = connection.CreateCommand();
        cmd.Transaction = snapshot;
        // Every row in chain order; SELECT * with name-based mapping tolerates old schemas.
        cmd.CommandText = "SELECT * FROM events ORDER BY sequence ASC;";
        using var reader = cmd.ExecuteReader();
        var columns = EventReader.ColumnMap(reader);
        if (!columns.TryGetValue("chain_hash", out var hashOrdinal))
            return new ChainWalk(false, false, 0, 0, null, null, false);

        // A marker row holding a NULL cannot be authenticated. The store never writes one, so it is damage, reported
        // as a failure of the whole walk: the marker names no trustworthy row.
        if (pendingBreak is { IsDamaged: true })
        {
            return new ChainWalk(true, false, 0, 0, null,
                "the re-chain marker (the chain_rechain row) holds a NULL value the store never writes: it was altered outside Metatron", false);
        }

        var previous = ChainHash.Genesis;
        long chained = 0, preChain = 0;
        var breakAhead = pendingBreak is not null;
        while (reader.Read())
        {
            long sequence;
            try
            {
                sequence = EventReader.Sequence(reader, columns);
            }
            catch (InvalidDataException ex)
            {
                return new ChainWalk(true, chained > 0, chained, preChain, null, ex.Message, false);
            }

            if (reader.IsDBNull(hashOrdinal))
            {
                if (!SqliteEventStore.IsLegalUnchainedRow(keyed: chainKey is not null, afterChainedRow: chained > 0))
                {
                    // A keyed walk can stop here before any chained row, so whether the log has a chain is read from
                    // the whole table.
                    return new ChainWalk(true, chained > 0 || AnyRowHashed(connection, snapshot), chained, preChain, sequence,
                        SqliteEventStore.UnchainedRowFailure(sequence, keyed: chainKey is not null), false);
                }

                preChain++;
                continue;
            }

            var stored = reader.GetFieldValue<byte[]>(hashOrdinal);

            // The first row at or above the break chains from the marker's old predecessor hash — accepted only when
            // the marker authenticates under this chain key and names the hash actually stored below the break.
            if (breakAhead && sequence >= pendingBreak!.Value.BreakSequence)
            {
                breakAhead = false;
                var crossing = pendingBreak.Value;
                var authentic = crossing.OldPredecessorHash.Length == ChainHash.Length
                    && crossing.NewPredecessorHash.Length == ChainHash.Length
                    && CryptographicOperations.FixedTimeEquals(
                        ChainHash.ComputeRechainMarker(chainKey, crossing.BreakSequence, crossing.OldPredecessorHash, crossing.NewPredecessorHash),
                        crossing.Marker);
                if (!authentic || !CryptographicOperations.FixedTimeEquals(previous, crossing.NewPredecessorHash))
                {
                    // Only the marker's MAC is keyed; a predecessor hash that differs from the one the marker names
                    // differs under every key.
                    return new ChainWalk(true, true, chained, preChain, sequence,
                        $"re-chain marker at sequence {crossing.BreakSequence} does not match the log", !authentic);
                }

                previous = crossing.OldPredecessorHash;
            }

            // A value the store never writes (a NULL, an out-of-range integer) is a divergence at this row, exactly as
            // the store's VerifyIntegrity reports it, never an exception out of the tamper check itself.
            ChainFrame frame;
            try
            {
                frame = FrameFromRow(reader, columns, sequence);
            }
            catch (InvalidDataException ex)
            {
                return new ChainWalk(true, true, chained, preChain, sequence, ex.Message, false);
            }

            var expected = ChainHash.Compute(chainKey, previous, frame);
            // Constant-time compare (matches the store-side VerifyIntegrity): no early-out on the integrity walk. A
            // stored hash that is not one digest long matches under no key, so only a full-length one depends on it.
            if (!CryptographicOperations.FixedTimeEquals(expected, stored))
            {
                return new ChainWalk(true, true, chained, preChain, sequence,
                    $"chain hash mismatch at sequence {sequence}", stored.Length == ChainHash.Length);
            }

            chained++;
            previous = stored;
        }

        // A marker whose break names no row is never left by a sanctioned re-chain (reaching the head removes it).
        if (breakAhead)
        {
            return new ChainWalk(true, chained > 0, chained, preChain, pendingBreak!.Value.BreakSequence,
                $"re-chain marker names sequence {pendingBreak.Value.BreakSequence}, beyond the log head", false);
        }

        return new ChainWalk(true, chained > 0, chained, preChain, null, null, false);
    }

    // The canonical chain frame of one row, framed exactly as the writer framed it (ADR-0017). Throws
    // InvalidDataException naming the row for a value the store never writes.
    internal static ChainFrame FrameFromRow(SqliteDataReader reader, Dictionary<string, int> columns, long sequence) => new()
    {
        Sequence = sequence,
        Id = EventReader.RequiredText(reader, columns, "id", sequence),
        OccurredAtText = EventReader.RequiredText(reader, columns, "occurred_at", sequence),
        StreamId = EventReader.RequiredText(reader, columns, "stream_id", sequence),
        Kind = EventReader.RequiredText(reader, columns, "kind", sequence),
        PayloadCodec = EventReader.PayloadCodec(reader, columns, sequence),
        // Framed as stored — TEXT becomes UTF-8 bytes, BLOBs stay raw; never decoded (ADR-0017).
        StoredPayload = EventReader.StoredPayload(reader, columns, sequence),
        SchemaVersion = EventReader.SchemaVersion(reader, columns, sequence),
        CorrelationId = EventReader.OptionalText(reader, columns, "correlation_id"),
        CausationId = EventReader.OptionalText(reader, columns, "causation_id"),
        Metadata = EventReader.OptionalText(reader, columns, "metadata"),
    };

    // The one re-chain break recorded by a bounded re-chain in progress (ADR-0086). IsDamaged marks a marker row with
    // a NULL column, which the store never writes.
    private readonly record struct RechainBreak(
        long BreakSequence,
        byte[] OldPredecessorHash,
        byte[] NewPredecessorHash,
        byte[] Marker,
        bool IsDamaged);

    // The in-progress re-chain break (ADR-0086), or null when none is recorded or the database predates the marker
    // table (migration #13) — an inspector must read old databases too, so a missing table is "no break", never an
    // error.
    private static RechainBreak? ReadRechainBreak(SqliteConnection connection, SqliteTransaction snapshot)
    {
        if (!TableExists(connection, snapshot, "chain_rechain"))
            return null;

        using var cmd = connection.CreateCommand();
        cmd.Transaction = snapshot;
        // chain_rechain holds at most one row, always keyed id = 1: the single break of the one re-chain in progress.
        cmd.CommandText = "SELECT break_sequence, old_predecessor_hash, new_predecessor_hash, marker FROM chain_rechain WHERE id = 1;";
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(2) || reader.IsDBNull(3))
            return new RechainBreak(0, [], [], [], IsDamaged: true);
        return new RechainBreak(reader.GetInt64(0), reader.GetFieldValue<byte[]>(1), reader.GetFieldValue<byte[]>(2), reader.GetFieldValue<byte[]>(3), IsDamaged: false);
    }

    // Whether any row of the log carries a chain hash, in the walk's snapshot. EXISTS stops at the first such row.
    private static bool AnyRowHashed(SqliteConnection connection, SqliteTransaction snapshot)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = snapshot;
        cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM events WHERE chain_hash IS NOT NULL);";
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    /// <summary>
    /// O(1) standalone head check (ADR-0052): reads the committed head anchor and the actual head row under
    /// a single read, recomputes the anchor, and returns a <see cref="HeadVerification"/>-shaped verdict.
    /// Does not walk the chain — catches tail-truncation and head-regression only. Used by
    /// <c>metatron verify --head</c>. <paramref name="chainKey"/> is the HMAC chain key (from
    /// <c>--chain-key-env</c>) for a keyed log, or null for an unkeyed SHA-256 chain — it must match the
    /// chain's key mode, or the anchor recompute will not match and a healthy keyed log reads as broken.
    /// Fail-closed: a non-empty log with no anchor is <c>NoAnchor</c>, and <c>PredatesAnchor</c> tells the two causes
    /// apart: a log written before the anchor existed (no <c>chain_head</c> table) or an anchor row removed later.
    /// <c>FailureDependsOnKey</c> marks an anchor whose MAC alone disagrees, which proves damage only once the key is
    /// known to be the writer's.
    /// </summary>
    internal static HeadCheck VerifyHeadOnly(SqliteConnection connection, SqliteTransaction snapshot, byte[]? chainKey)
    {
        var head = ReadHeadState(connection, snapshot);

        if (!head.HasAnchorTable)
        {
            // No anchor table. An empty log is vacuously intact; a non-empty one has no anchor to check, which fails
            // closed, because a missing anchor cannot prove the tail is whole.
            return head.ActualHead == 0
                ? new HeadCheck(HeadIntegrityStatus.Empty, 0L, null, PredatesAnchor: true)
                : new HeadCheck(HeadIntegrityStatus.NoAnchor, head.ActualHead, SqliteEventStore.MissingHeadAnchorFault(head.ActualHead),
                    PredatesAnchor: true);
        }

        // The store writes the anchor row NOT NULL; a NULL in it is damage, and a damaged anchor proves nothing
        // about the tail, so it fails closed whatever the events table holds.
        if (head.AnchorRowDamaged)
            return new HeadCheck(HeadIntegrityStatus.AnchorMismatch, head.ActualHead, DamagedAnchorMessage);

        // Empty events table: vacuously intact only if no anchor remembers a non-zero head. An anchor recording
        // head_sequence > 0 over an emptied events table is tail-truncation to zero, total data loss. A missing
        // anchor row on an empty log is a genuinely fresh log (the anchor is seeded on first append), not the
        // laundering case.
        if (head.ActualHead == 0)
        {
            return head.HasAnchorRow && head.RecordedSequence > 0 && AnchorDisagreement(head, chainKey) is { } emptied
                ? new HeadCheck(HeadIntegrityStatus.TailTruncated, 0L, emptied.Failure)
                : new HeadCheck(HeadIntegrityStatus.Empty, 0L, null);
        }

        // Non-empty from here: a missing anchor row cannot rule out a cut tail.
        if (!head.HasAnchorRow)
            return new HeadCheck(HeadIntegrityStatus.NoAnchor, head.ActualHead, SqliteEventStore.MissingHeadAnchorFault(head.ActualHead));

        // A head hash that is not a digest at all is a damaged or rewritten head row: an anchor mismatch, never a
        // usage error. Checked after a truncated tail, which the disagreement below names first.
        if (head.ActualHead >= head.RecordedSequence && MalformedHeadHash(head) is { } malformed)
            return new HeadCheck(HeadIntegrityStatus.AnchorMismatch, head.ActualHead, malformed);

        // Recompute the anchor under the same key mode as the chain (keyed via --chain-key-env, else unkeyed).
        if (AnchorDisagreement(head, chainKey) is { } disagreement)
        {
            return new HeadCheck(
                head.ActualHead < head.RecordedSequence ? HeadIntegrityStatus.TailTruncated : HeadIntegrityStatus.AnchorMismatch,
                head.ActualHead,
                disagreement.Failure,
                FailureDependsOnKey: disagreement.DependsOnKey);
        }

        return new HeadCheck(HeadIntegrityStatus.Intact, head.ActualHead, null);
    }

    /// <summary>The outcome of the O(1) head check; <see cref="IsIntact"/> follows the status, as in <see cref="HeadVerification"/>.</summary>
    internal readonly record struct HeadCheck(
        HeadIntegrityStatus Status,
        long HeadSequence,
        string? Failure,
        bool PredatesAnchor = false,
        bool FailureDependsOnKey = false)
    {
        public bool IsIntact => Status is HeadIntegrityStatus.Intact or HeadIntegrityStatus.Empty;
    }

    /// <summary>
    /// The outcome of the head-anchor check in a full verify. <see cref="FirstDivergence"/> is the sequence the store's
    /// <c>VerifyIntegrity</c> reports for the same failure; <see cref="FailureDependsOnKey"/> is as in <see cref="HeadCheck"/>.
    /// </summary>
    internal readonly record struct AnchorCheck(bool HasAnchor, string? Failure, long? FirstDivergence, bool FailureDependsOnKey = false);

    // Why a present, undamaged anchor does not vouch for the actual head, or null when it does. The sequences are
    // compared first, because they are stored in the clear and disagree under every key: a head below the anchor is a
    // truncated tail, a head above it an anchor rolled back or events appended outside the store. Only with the two
    // sequences equal does the MAC decide, and a MAC recomputed under a key other than the writer's never matches.
    // With the sequences equal, the caller has already refused a head hash that is not one digest long.
    private static (string Failure, bool DependsOnKey)? AnchorDisagreement(HeadState head, byte[]? chainKey)
    {
        if (head.ActualHead < head.RecordedSequence)
        {
            return (head.ActualHead == 0
                ? $"log head was truncated to empty: the head anchor records sequence {head.RecordedSequence}, but the events table is now empty (total truncation)"
                : $"log head was truncated: the head anchor records sequence {head.RecordedSequence}, but the log's head is sequence {head.ActualHead}",
                false);
        }
        if (head.ActualHead > head.RecordedSequence)
        {
            return ($"the head anchor records sequence {head.RecordedSequence}, but the log's head is sequence {head.ActualHead}: "
                + "the anchor was rolled back, or events were appended outside Metatron", false);
        }

        return AnchorMatches(head, chainKey)
            ? null
            : ($"head anchor mismatch at sequence {head.ActualHead}: the recorded anchor does not match the head row's chain hash, "
                + "so the head row or the anchor was rewritten", head.RecordedAnchor.Length == ChainHash.Length);
    }

    /// <summary>
    /// Checks the committed head anchor (Metatron ADR-0025) — the tail-truncation detector — for a full verify.
    /// Recomputes the anchor from the actual head (max sequence + its stored chain hash) under the same chain
    /// mode/key and compares it to the recorded row. Returns HasAnchor=false with no failure only when the anchor
    /// does not apply: the log is empty, or it has no anchor table and its head row carries no chain hash. A
    /// non-empty log with no anchor over a chained head, with or without the table, fails closed, exactly like the
    /// store's <c>VerifyIntegrity</c> and <c>verify --head</c>. A keyed anchor verifies only with the writer's key.
    /// A failure carries the sequence the store's <c>VerifyIntegrity</c> reports as its first divergence: the first
    /// missing sequence for a truncated tail, otherwise the head.
    /// </summary>
    internal static AnchorCheck VerifyHeadAnchor(SqliteConnection connection, SqliteTransaction snapshot, byte[]? chainKey)
    {
        var head = ReadHeadState(connection, snapshot);
        if (!head.HasAnchorTable)
        {
            // No anchor table. Not applicable while the head row carries no chain hash: an empty log, or a log with no
            // chain, which the chain-absent verdict answers. A chained head with no anchor cannot rule out a cut tail.
            return head.HeadRowHashed
                ? new AnchorCheck(false, SqliteEventStore.MissingHeadAnchorFault(head.ActualHead), head.ActualHead)
                : new AnchorCheck(false, null, null);
        }

        if (head.AnchorRowDamaged)
            return new AnchorCheck(true, DamagedAnchorMessage, head.ActualHead);

        if (!head.HasAnchorRow)
        {
            // Table present but the anchor row is gone. On an empty log that is legitimate (no head to anchor yet). On a
            // non-empty log it fails closed, matching VerifyHeadOnly and the store's VerifyIntegrity.
            return head.ActualHead == 0
                ? new AnchorCheck(false, null, null)
                : new AnchorCheck(false, SqliteEventStore.MissingHeadAnchorFault(head.ActualHead), head.ActualHead);
        }

        if (MalformedHeadHash(head) is { } malformed)
            return new AnchorCheck(true, malformed, head.ActualHead);

        // Sequence drift alone is also a failure: an anchor recording head N over a log whose head is now M.
        if (AnchorDisagreement(head, chainKey) is { } disagreement)
        {
            var firstDivergence = head.ActualHead < head.RecordedSequence ? head.ActualHead + 1 : head.ActualHead;
            return new AnchorCheck(true, disagreement.Failure, firstDivergence, disagreement.DependsOnKey);
        }

        return new AnchorCheck(true, null, null);
    }

    /// <summary>
    /// Whether the committed anchor recomputes over the actual head under <paramref name="chainKey"/> (unkeyed when it is
    /// null): the anchor's share of the evidence <see cref="ChainKeyEvidence"/> weighs. An anchor that is absent or
    /// damaged, or that names another sequence than the head, recomputes under no key.
    /// </summary>
    internal static bool AnchorRecomputes(SqliteConnection connection, SqliteTransaction snapshot, byte[]? chainKey)
    {
        var head = ReadHeadState(connection, snapshot);
        return head.HasAnchorRow && !head.AnchorRowDamaged && head.RecordedSequence == head.ActualHead
            && MalformedHeadHash(head) is null && AnchorMatches(head, chainKey);
    }

    private const string DamagedAnchorMessage =
        "the head anchor row (chain_head) holds a NULL value the store never writes: it was altered outside Metatron, so the tail cannot be checked";

    // What the head-anchor checks read, all from one snapshot. AnchorRowDamaged marks an anchor row with a NULL column;
    // HeadRowHashed, read only when there is no anchor table, marks a head row that carries a chain hash.
    private readonly record struct HeadState(
        long ActualHead,
        byte[] HeadHash,
        bool HasAnchorTable,
        bool HasAnchorRow,
        long RecordedSequence,
        byte[] RecordedAnchor,
        bool AnchorRowDamaged = false,
        bool HeadRowHashed = false);

    private static HeadState ReadHeadState(SqliteConnection connection, SqliteTransaction snapshot)
    {
        // Every read below runs in the caller's one deferred read snapshot: a concurrent append committing between the
        // head read and the anchor read would otherwise yield a false truncation or mismatch (ADR-0046 closes the same
        // hazard in the store). Read-only: the caller disposes the snapshot, which rolls it back.

        // The anchor table exists only on stores migrated to #8 (0.22 and later). Checked first, because a store
        // older than migration #6 (pre-0.14) has no chain_hash column either, and naming it would fail the query.
        // Without an anchor the head hash is never used, so only the head sequence and whether it carries a hash are read.
        if (!TableExists(connection, snapshot, "chain_head"))
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = snapshot;
            // The newest row via the primary-key index: its sequence, and 1 when it carries a chain hash, else 0. A schema
            // with no chain_hash column has no hash to carry, so the flag is the constant 0 there. No row means an empty log.
            cmd.CommandText = ColumnExists(connection, snapshot, "events", "chain_hash")
                ? "SELECT sequence, chain_hash IS NOT NULL FROM events ORDER BY sequence DESC LIMIT 1;"
                : "SELECT sequence, 0 FROM events ORDER BY sequence DESC LIMIT 1;";
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return new HeadState(0, ChainHash.Genesis, HasAnchorTable: false, HasAnchorRow: false, 0, []);
            return new HeadState(reader.GetInt64(0), ChainHash.Genesis, HasAnchorTable: false, HasAnchorRow: false, 0, [],
                HeadRowHashed: reader.GetInt64(1) != 0);
        }

        // The actual head: the highest sequence and its stored chain hash (genesis for a pre-chain head row).
        long actualHead = 0;
        var headHash = ChainHash.Genesis;
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = snapshot;
            // The newest row via the primary-key index; no row means an empty log.
            cmd.CommandText = "SELECT sequence, chain_hash FROM events ORDER BY sequence DESC LIMIT 1;";
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                actualHead = reader.GetInt64(0);
                headHash = reader.IsDBNull(1) ? ChainHash.Genesis : reader.GetFieldValue<byte[]>(1);
            }
        }

        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = snapshot;
            // chain_head holds at most one row, always keyed id = 1: the committed anchor of the current head.
            cmd.CommandText = "SELECT head_sequence, head_anchor FROM chain_head WHERE id = 1;";
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return new HeadState(actualHead, headHash, HasAnchorTable: true, HasAnchorRow: false, 0, []);
            if (reader.IsDBNull(0) || reader.IsDBNull(1))
                return new HeadState(actualHead, headHash, HasAnchorTable: true, HasAnchorRow: true, 0, [], AnchorRowDamaged: true);
            return new HeadState(actualHead, headHash, HasAnchorTable: true, HasAnchorRow: true, reader.GetInt64(0), reader.GetFieldValue<byte[]>(1));
        }
    }

    // A stored head chain hash of the wrong length cannot be recomputed into an anchor; it is itself the finding.
    private static string? MalformedHeadHash(HeadState head) =>
        head.HeadHash.Length == ChainHash.Length
            ? null
            : $"the head row (sequence {head.ActualHead}) stores a {head.HeadHash.Length}-byte chain hash where a "
              + $"{ChainHash.Length}-byte digest belongs: the head row is damaged or was rewritten";

    private static bool AnchorMatches(HeadState head, byte[]? chainKey)
    {
        var expected = ChainHash.ComputeHeadAnchor(chainKey, head.ActualHead, head.HeadHash);
        // Constant-time compare, matching the store-side check.
        return head.RecordedSequence == head.ActualHead && CryptographicOperations.FixedTimeEquals(expected, head.RecordedAnchor);
    }

    private static bool ColumnExists(SqliteConnection connection, SqliteTransaction snapshot, string table, string column)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = snapshot;
        // pragma_table_info, the table-valued form of PRAGMA table_info, returns one row per column of the named table;
        // the query returns one row when the column exists and none otherwise.
        cmd.CommandText = "SELECT 1 FROM pragma_table_info($table) WHERE name = $column;";
        cmd.Parameters.AddWithValue("$table", table);
        cmd.Parameters.AddWithValue("$column", column);
        return cmd.ExecuteScalar() is not null;
    }

    private static bool TableExists(SqliteConnection connection, SqliteTransaction snapshot, string table)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = snapshot;
        // sqlite_master lists every table; the query returns one row when the table exists and none otherwise.
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name;";
        cmd.Parameters.AddWithValue("$name", table);
        return cmd.ExecuteScalar() is not null;
    }
}
