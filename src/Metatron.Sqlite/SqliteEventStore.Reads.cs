using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

// The read port: the ordered and bounded reads, the streaming reads with their bounded paging (ADR-0058/0060),
// and the one row mapper every read shares.
public sealed partial class SqliteEventStore
{
    // The envelope column list every event read selects, in the order ReadAll reads by ordinal. Defined once and
    // spliced into each query as a compile-time constant, so no copy can drift and silently misread a column.
    private const string EnvelopeColumns =
        "sequence, id, occurred_at, stream_id, kind, payload, schema_version, payload_codec, correlation_id, causation_id, metadata";

    // The envelope columns plus the stored chain hash (ordinal 11), for the chain walks: FrameFromRow reads the
    // envelope columns by ordinal, and the walk reads the hash after them.
    private const string ChainedColumns = EnvelopeColumns + ", chain_hash";

    /// <inheritdoc/>
    public long LastSequence => ExecuteRead(ReadHeadSequence);

    // The current head sequence (highest appended): the one owner of this query, shared by LastSequence and by the
    // replication pump, which reads it on the gated writer connection to pin its durable position to exactly what a
    // -wal capture covers (ADR-0030). `COALESCE(..., 0)` yields 0 for an empty log (`MAX` over no rows is `NULL`).
    private static long ReadHeadSequence(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(sequence), 0) FROM events;";
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // The first row of an executed point-lookup command, or null when it matched none.
    private EventEnvelope? ReadSingleOrNull(SqliteCommand cmd)
    {
        var rows = ReadAll(cmd);
        return rows.Count == 0 ? null : rows[0];
    }

    /// <inheritdoc/>
    public IReadOnlyList<EventEnvelope> ReadFrom(long afterSequence = 0) => ExecuteRead(connection =>
    {
        using var cmd = connection.CreateCommand();
        // Ordered replay: every event after (exclusive of) $after, oldest-first. `$after = 0` reads the whole
        // log; ascending order is what fold/replay and replay-to-sequence depend on.
        cmd.CommandText =
            $"""
            SELECT {EnvelopeColumns}
            FROM events
            WHERE sequence > $after
            ORDER BY sequence ASC;
            """;
        cmd.Parameters.AddWithValue("$after", afterSequence);
        return (IReadOnlyList<EventEnvelope>)ReadAll(cmd);
    });

    /// <inheritdoc/>
    public IReadOnlyList<EventEnvelope> ReadFrom(long afterSequence, int limit)
    {
        // Bounded forward page (ADR-0005). Guard non-positive limits here: SQLite treats a negative LIMIT as
        // "no limit", which would silently turn a bounded read into a full scan — so map limit <= 0 to empty.
        if (limit <= 0)
            return [];

        return ExecuteRead(connection =>
        {
            using var cmd = connection.CreateCommand();
            // Same ordered forward read as ReadFrom, but capped at $limit rows — the LIMIT lets SQLite stop after
            // the first $limit matches of the sequence PK index rather than materializing the whole tail.
            cmd.CommandText =
                $"""
                SELECT {EnvelopeColumns}
                FROM events
                WHERE sequence > $after
                ORDER BY sequence ASC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$after", afterSequence);
            cmd.Parameters.AddWithValue("$limit", limit);
            return (IReadOnlyList<EventEnvelope>)ReadAll(cmd);
        });
    }

    /// <inheritdoc/>
    public IReadOnlyList<EventEnvelope> ReadStream(string streamId, long afterSequence = 0)
    {
        ArgumentNullException.ThrowIfNull(streamId);

        return ExecuteRead(connection =>
        {
            using var cmd = connection.CreateCommand();
            // Per-stream ordered read (ADR-0005). `WHERE stream_id = … AND sequence > …` followed by
            // `ORDER BY sequence` is served directly by ix_events_stream(stream_id, sequence): an index range
            // seek on the (stream_id, sequence) prefix, already sorted — no table scan, no sort step.
            cmd.CommandText =
                $"""
                SELECT {EnvelopeColumns}
                FROM events
                WHERE stream_id = $stream AND sequence > $after
                ORDER BY sequence ASC;
                """;
            cmd.Parameters.AddWithValue("$stream", streamId);
            cmd.Parameters.AddWithValue("$after", afterSequence);
            return (IReadOnlyList<EventEnvelope>)ReadAll(cmd);
        });
    }

    /// <inheritdoc/>
    public IReadOnlyList<EventEnvelope> ReadLatest(int count)
    {
        // Bounded tail read (ADR-0005). Guard non-positive counts — and SQLite's "negative LIMIT = unbounded"
        // footgun — by mapping count <= 0 to empty.
        if (count <= 0)
            return [];

        return ExecuteRead(connection =>
        {
            using var cmd = connection.CreateCommand();
            // Grab the newest `count` rows by walking the sequence PK index backwards (DESC) and stopping at
            // $count — genuinely bounded, never a scan-and-take. The rows arrive newest-first, so reverse in
            // memory to hand back the ascending order every other read promises.
            cmd.CommandText =
                $"""
                SELECT {EnvelopeColumns}
                FROM events
                ORDER BY sequence DESC
                LIMIT $count;
                """;
            cmd.Parameters.AddWithValue("$count", count);

            var events = ReadAll(cmd);
            events.Reverse();
            return (IReadOnlyList<EventEnvelope>)events;
        });
    }

    // The statement ReadStreamLatest runs: ReadLatest's "walk the index backwards, stop at $count" query, narrowed to
    // one stream. The composite ix_events_stream(stream_id, sequence) index (migration #1) serves `WHERE stream_id = …
    // ORDER BY sequence DESC` as a backward index-range scan on the (stream_id, sequence) prefix, already sorted, so
    // LIMIT stops after $count rows: O(count), with no table scan and no sort step. Internal so the query-plan test
    // EXPLAINs this exact text rather than a copy that could drift from it.
    internal const string ReadStreamLatestSql =
        $"""
        SELECT {EnvelopeColumns}
        FROM events
        WHERE stream_id = $stream
        ORDER BY sequence DESC
        LIMIT $count;
        """;

    // The statement ReadBySequence runs: an O(1) point lookup. `sequence` is the table's INTEGER PRIMARY KEY (a rowid
    // alias), so this is a direct primary-key seek, the by-position twin of ReadById's by-id seek (ADR-0077). At most
    // one row. Internal so the query-plan test EXPLAINs this exact text.
    internal const string ReadBySequenceSql =
        $"""
        SELECT {EnvelopeColumns}
        FROM events
        WHERE sequence = $seq
        LIMIT 1;
        """;

    /// <inheritdoc/>
    public IReadOnlyList<EventEnvelope> ReadStreamLatest(string streamId, int count)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        // Bounded, stream-scoped tail read (ADR-0077). Same non-positive-count guard as ReadLatest — and the
        // same reason: SQLite reads a negative LIMIT as "no limit", which would turn a bounded read into a full
        // stream scan, so map count <= 0 to empty.
        if (count <= 0)
            return [];

        return ExecuteRead(connection =>
        {
            using var cmd = connection.CreateCommand();
            // Rows arrive newest-first, so reverse in memory to hand back the ascending order every read promises.
            cmd.CommandText = ReadStreamLatestSql;
            cmd.Parameters.AddWithValue("$stream", streamId);
            cmd.Parameters.AddWithValue("$count", count);

            var events = ReadAll(cmd);
            events.Reverse();
            return (IReadOnlyList<EventEnvelope>)events;
        });
    }

    /// <inheritdoc/>
    public IReadOnlyList<EventEnvelope> ReadByCorrelation(string correlationId)
    {
        ArgumentNullException.ThrowIfNull(correlationId);

        return ExecuteRead(connection =>
        {
            using var cmd = connection.CreateCommand();
            // All events of one correlation, ascending (ADR-0057). `WHERE correlation_id = … ORDER BY sequence`
            // is served directly by the partial ix_events_correlation(correlation_id, sequence) index
            // (migration #10): an index range seek, already sorted — no table scan, no sort step. The partial
            // index holds only rows that carry a correlation, so the common null-correlation rows are skipped.
            cmd.CommandText =
                $"""
                SELECT {EnvelopeColumns}
                FROM events
                WHERE correlation_id = $correlation
                ORDER BY sequence ASC;
                """;
            cmd.Parameters.AddWithValue("$correlation", correlationId);
            return (IReadOnlyList<EventEnvelope>)ReadAll(cmd);
        });
    }

    /// <inheritdoc/>
    public EventEnvelope? ReadById(string id)
    {
        ArgumentNullException.ThrowIfNull(id);

        return ExecuteRead(EventEnvelope? (connection) =>
        {
            using var cmd = connection.CreateCommand();
            // O(1) point lookup on the `id UNIQUE` index (migration #1) — the primitive for hopping a causation
            // id back to the event it names (ADR-0057). At most one row, since id is UNIQUE.
            cmd.CommandText =
                $"""
                SELECT {EnvelopeColumns}
                FROM events
                WHERE id = $id
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$id", id);
            return ReadSingleOrNull(cmd);
        });
    }

    /// <inheritdoc/>
    public EventEnvelope? ReadBySequence(long sequence)
    {
        // Sequences are 1-based and assigned by the store, so anything <= 0 can never name a row — short-circuit
        // before touching the DB (ADR-0077). A real-but-absent sequence (past the head, or truncated away) falls
        // through to the query and returns null naturally.
        if (sequence <= 0)
            return null;

        return ExecuteRead(EventEnvelope? (connection) =>
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = ReadBySequenceSql;
            cmd.Parameters.AddWithValue("$seq", sequence);
            return ReadSingleOrNull(cmd);
        });
    }

    // The fixed page size for the streaming reads (ADR-0058) and the bounded internal paging behind them
    // (ADR-0060). 1000 matches Replayer.PageSize — large enough that per-page query overhead is negligible
    // against a fold, small enough that the working set is a few hundred KB regardless of N. Exposed internal
    // so the bounded-paging test can assert no page ever exceeds it.
    internal const int StreamingReadPageSize = 1000;

    /// <inheritdoc/>
    public IAsyncEnumerable<EventEnvelope> ReadFromAsync(long afterSequence = 0, CancellationToken cancellationToken = default) =>
        StreamEvents(ReadFromPages(afterSequence), cancellationToken);

    /// <inheritdoc/>
    public IAsyncEnumerable<EventEnvelope> ReadStreamAsync(string streamId, long afterSequence = 0, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        return StreamEvents(ReadStreamPages(streamId, afterSequence), cancellationToken);
    }

    /// <inheritdoc/>
    public IAsyncEnumerable<EventEnvelope> ReadByCorrelationAsync(string correlationId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(correlationId);
        return StreamEvents(ReadByCorrelationPages(correlationId), cancellationToken);
    }

    // Flattens a bounded page generator into a non-blocking async event stream (ADR-0058). SQLite has no async
    // I/O — Microsoft.Data.Sqlite is sync-over-async — so rather than fake parallel I/O, each page's synchronous
    // read is advanced on the thread pool (one MoveNext == exactly one bounded read), keeping the caller's async
    // context free during it. Peak memory is one page (ADR-0060). Cancellation is honored at page boundaries.
    // The enumerator is driven strictly sequentially (each Task.Run is awaited before the next), so its state and
    // per-page connection never cross threads concurrently.
    private static async IAsyncEnumerable<EventEnvelope> StreamEvents(
        IEnumerable<IReadOnlyList<EventEnvelope>> pages, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var pager = pages.GetEnumerator();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // One MoveNext runs the generator body up to its next yield = one bounded SQLite page read; offloaded
            // so the synchronous read does not block the caller's async context. Current is read on the same hop.
            var (moved, page) = await Task.Run(
                () => pager.MoveNext() ? (true, pager.Current) : (false, (IReadOnlyList<EventEnvelope>?)null),
                cancellationToken).ConfigureAwait(false);
            if (!moved || page is null)
                yield break;
            foreach (var @event in page)
                yield return @event;
        }
    }

    // The shared bounded-paging plumbing (ADR-0060), reused by ReadFromAsync. Yields the forward read in pages of
    // at most StreamingReadPageSize rows so a cold fold over a huge log never materializes more than one page. The
    // upper bound is the head captured on the first page, so the set is exactly "events after afterSequence as of
    // the call" — newer appends (sequence > upper) are excluded, matching the single-statement ReadFrom snapshot.
    // Per-page reads with a keyset cursor (no transaction held across pages), identical in shape to Replayer.FoldFrom
    // and the cold-archive CountingPages. White-box tested directly for the page bound.
    internal IEnumerable<IReadOnlyList<EventEnvelope>> ReadFromPages(long afterSequence) =>
        KeysetPages(afterSequence, () => LastSequence, StreamingReadPageSize,
            (cursor, upper) => ReadRangePage(cursor, upper, StreamingReadPageSize));

    // The per-stream twin of ReadFromPages (ADR-0060), backing ReadStreamAsync. Same keyset paging, but each page
    // is a single stream's range, served by ix_events_stream — so even a stream sparse across the global sequence
    // stays memory-bounded. The cursor is the global sequence of the last matching row.
    internal IEnumerable<IReadOnlyList<EventEnvelope>> ReadStreamPages(string streamId, long afterSequence) =>
        KeysetPages(afterSequence, () => LastSequence, StreamingReadPageSize,
            (cursor, upper) => ReadStreamRangePage(streamId, cursor, upper, StreamingReadPageSize));

    // The correlation twin of ReadFromPages (ADR-0060), backing ReadByCorrelationAsync. Same keyset paging by
    // global sequence, but each page is one correlation's range, served by the partial ix_events_correlation —
    // so even a correlation sparse across the global sequence stays memory-bounded. Cursor 0 starts at the log
    // head; the upper bound is the head captured on the first page (newer appends excluded), matching ReadFrom.
    internal IEnumerable<IReadOnlyList<EventEnvelope>> ReadByCorrelationPages(string correlationId) =>
        KeysetPages(0, () => LastSequence, StreamingReadPageSize,
            (cursor, upper) => ReadCorrelationRangePage(correlationId, cursor, upper, StreamingReadPageSize));

    // The keyset-paging loop every bounded paged read shares: the streaming reads above, the cold-archive export and
    // the re-key's replay digest. Starting after `afterSequence`, it reads a page through `readPage(cursor, upper)` —
    // a bounded read of rows with cursor < sequence <= upper, ascending, at most `pageSize` of them — and yields it,
    // then moves the cursor to the page's last sequence. An empty page, or a short one (LIMIT stops only at
    // `pageSize` matches), exhausted the range. No transaction is held across pages. `readUpperBound` runs once, when
    // enumeration starts rather than when this is called, so the range is "as of the first page": later appends lie
    // above the bound and are excluded.
    internal static IEnumerable<IReadOnlyList<EventEnvelope>> KeysetPages(
        long afterSequence, Func<long> readUpperBound, int pageSize, Func<long, long, IReadOnlyList<EventEnvelope>> readPage)
    {
        var upper = readUpperBound();
        var cursor = afterSequence;
        while (cursor < upper)
        {
            var page = readPage(cursor, upper);
            if (page.Count == 0)
                yield break;
            yield return page;
            if (page.Count < pageSize)
                yield break;
            cursor = page[^1].Sequence;
        }
    }

    /// <inheritdoc/>
    public long StreamVersion(string streamId)
    {
        ArgumentNullException.ThrowIfNull(streamId);

        return ExecuteRead(connection => ReadStreamVersion(connection, null, streamId));
    }

    // One bounded ascending page of the closed range — events with afterSequence < sequence <= toSequence,
    // at most $limit rows. The cold-archive export pages through this (advancing afterSequence to each page's
    // last sequence) so it never materializes the whole segment, mirroring the ReadFrom(after, limit) cursor
    // primitive (ADR-0005). Shared with SqliteMaintenance so range reads decode payloads identically.
    internal IReadOnlyList<EventEnvelope> ReadRangePage(long afterSequence, long toSequence, int limit) =>
        ReadBoundedPage(
            $"""
            SELECT {EnvelopeColumns}
            FROM events
            WHERE sequence > $after AND sequence <= $to
            ORDER BY sequence ASC
            LIMIT $limit;
            """,
            filter: null, afterSequence, toSequence, limit);

    // One bounded ascending page of a single stream — events with afterSequence < sequence <= toSequence for
    // streamId, at most $limit rows. The per-stream twin of ReadRangePage backing ReadStreamAsync's bounded
    // paging (ADR-0058/0060): `WHERE stream_id = …` AND the sequence range is served directly by
    // ix_events_stream(stream_id, sequence) — an index range seek, already sorted, no table scan, no sort step.
    internal IReadOnlyList<EventEnvelope> ReadStreamRangePage(string streamId, long afterSequence, long toSequence, int limit)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        return ReadBoundedPage(
            $"""
            SELECT {EnvelopeColumns}
            FROM events
            WHERE stream_id = $stream AND sequence > $after AND sequence <= $to
            ORDER BY sequence ASC
            LIMIT $limit;
            """,
            ("$stream", streamId), afterSequence, toSequence, limit);
    }

    // One bounded ascending page of a single correlation — events with afterSequence < sequence <= toSequence
    // carrying correlationId, at most $limit rows. The correlation twin of ReadStreamRangePage backing
    // ReadByCorrelationAsync's bounded paging (ADR-0057/0060): `WHERE correlation_id = …` AND the sequence range is
    // served directly by the partial ix_events_correlation(correlation_id, sequence) — an index range seek,
    // already sorted, no table scan.
    internal IReadOnlyList<EventEnvelope> ReadCorrelationRangePage(string correlationId, long afterSequence, long toSequence, int limit)
    {
        ArgumentNullException.ThrowIfNull(correlationId);
        return ReadBoundedPage(
            $"""
            SELECT {EnvelopeColumns}
            FROM events
            WHERE correlation_id = $correlation AND sequence > $after AND sequence <= $to
            ORDER BY sequence ASC
            LIMIT $limit;
            """,
            ("$correlation", correlationId), afterSequence, toSequence, limit);
    }

    // Runs one of the three bounded-page queries above: binds the optional filter value and the ($after, $to, $limit)
    // window, and decodes the rows. A limit <= 0 returns empty without a query, because SQLite treats a negative
    // `LIMIT` as unbounded — the same footgun ReadFrom guards — which would turn a bounded page into a full scan.
    private IReadOnlyList<EventEnvelope> ReadBoundedPage(
        string pageSql, (string Name, string Value)? filter, long afterSequence, long toSequence, int limit)
    {
        if (limit <= 0)
            return [];

        return ExecuteRead(connection =>
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = pageSql;
            if (filter is { } bound)
                cmd.Parameters.AddWithValue(bound.Name, bound.Value);
            cmd.Parameters.AddWithValue("$after", afterSequence);
            cmd.Parameters.AddWithValue("$to", toSequence);
            cmd.Parameters.AddWithValue("$limit", limit);
            return (IReadOnlyList<EventEnvelope>)ReadAll(cmd);
        });
    }

    // Materializes every row of an executed read command, preserving row order. Rows are buffered RAW
    // and decoded only after the reader closes, so shredding key-table lookups (ADR-0018) can run on the
    // same connection, in the command's transaction. All reads SELECT the same columns in the same order, so one
    // mapper keeps them from drifting.
    private List<EventEnvelope> ReadAll(SqliteCommand cmd)
    {
        var rows = new List<RawEventRow>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
                rows.Add(ReadRawRow(reader));
        }

        var events = new List<EventEnvelope>(rows.Count);
        foreach (var row in rows)
            events.Add(ToEnvelope(row, cmd.Connection!, cmd.Transaction));
        return events;
    }

    // Reads one stored row. The store writes every column below NOT NULL and in range, but SQLite does not enforce a
    // column's type, so an edit outside the store can leave a NULL (the reader throws InvalidOperationException, or
    // returns DBNull for the untyped payload) or an integer too large for its field (OverflowException). A read then
    // fails with InvalidDataException naming the row (the same type a corrupt compressed payload raises) instead of
    // a reader exception with no sequence in it. VerifyIntegrity reports the same row as a divergence.
    private static RawEventRow ReadRawRow(SqliteDataReader reader)
    {
        var sequence = reader.GetInt64(0);
        if (reader.IsDBNull(5))
            throw DamagedRow(sequence, innerException: null);

        try
        {
            return new RawEventRow(
                sequence,
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetValue(5),
                reader.GetInt32(6),
                reader.GetInt64(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10));
        }
        catch (Exception ex) when (ex is InvalidOperationException or OverflowException)
        {
            throw DamagedRow(sequence, ex);
        }
    }

    private static InvalidDataException DamagedRow(long sequence, Exception? innerException) => new(
        string.Create(CultureInfo.InvariantCulture,
            $"The event at sequence {sequence} holds a NULL or out-of-range value the store never writes: ")
            + "the row was altered outside the store.",
        innerException);

    // A stored row exactly as the database holds it: Payload is string (TEXT) or byte[] (BLOB) per codec.
    private sealed record RawEventRow(
        long Sequence,
        string Id,
        string OccurredAtText,
        string StreamId,
        string Kind,
        object Payload,
        int SchemaVersion,
        long Codec,
        string? CorrelationId,
        string? CausationId,
        string? Metadata);

    private EventEnvelope ToEnvelope(RawEventRow row, SqliteConnection connection, SqliteTransaction? transaction) => new()
    {
        Sequence = row.Sequence,
        Id = row.Id,
        OccurredAt = ParseStoredInstant(row.OccurredAtText),
        StreamId = row.StreamId,
        Kind = row.Kind,
        Payload = DecodePayload(row, connection, transaction),
        SchemaVersion = row.SchemaVersion,
        // Nullable causality metadata (ADR-0011): SQL NULL — including every pre-migration row — maps to null.
        CorrelationId = row.CorrelationId,
        CausationId = row.CausationId,
        Metadata = row.Metadata,
    };
}
