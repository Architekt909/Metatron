using Metatron.Security;
using Metatron.Sqlite;
using Microsoft.Data.Sqlite;

namespace Metatron.Tests.Fakes;

/// <summary>
/// Out-of-band raw-SQL access to a Metatron SQLite database, bypassing the store entirely — the "different
/// tool quietly rewrites a row" attack the tamper-evident chain (ADR-0017) and the encrypted payload codec
/// (ADR-0018) exist to expose. Opens its own connection via the factory (so it honours the DB password).
/// </summary>
internal static class SqliteRaw
{
    /// <summary>Run an arbitrary statement against the database, outside the store's gate.</summary>
    internal static void Exec(SqliteConnectionFactory factory, string sql)
    {
        using var conn = factory.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Insert <paramref name="count"/> rows the way a store written before the hash chain existed (ADR-0017) wrote them:
    /// present, with a NULL <c>chain_hash</c>, the adoption scenario. Row <c>i</c> (from 1) has id <c>old-i</c>, stream
    /// <c>s</c>, kind <c>test.n.v1</c> and payload <c>{"n":-i}</c>, so it never collides with a test's own appends, and
    /// the rows are one second apart. The rows take the next sequences, so call this on an empty log to get a prefix.
    /// On a file that has the <c>chain_head</c> table (migration #8), it then writes the unkeyed head anchor of the new
    /// head, as the adoption open of such a log does (ADR-0025): a non-empty, migrated log with no anchor row is refused
    /// by every chain write. On an older schema it writes none, and the store's migration #8 seeds it on open.
    /// </summary>
    internal static void InsertPreChainRows(SqliteConnectionFactory factory, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        var firstOccurredAt = new DateTimeOffset(2026, 6, 1, 11, 0, 0, TimeSpan.Zero);
        using var conn = factory.Open();
        using var transaction = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        // chain_hash is left out, so it stays NULL; sequence is the rowid, so SQLite assigns the next one.
        cmd.CommandText =
            "INSERT INTO events (id, occurred_at, stream_id, kind, payload, schema_version) " +
            "VALUES ($id, $at, 's', 'test.n.v1', $payload, 1);";
        var id = cmd.Parameters.Add("$id", SqliteType.Text);
        var at = cmd.Parameters.Add("$at", SqliteType.Text);
        var payload = cmd.Parameters.Add("$payload", SqliteType.Text);
        for (var i = 1; i <= count; i++)
        {
            id.Value = $"old-{i}";
            // The round-trip ("O") form is the text the store itself writes for occurred_at.
            at.Value = firstOccurredAt.AddSeconds(i - 1).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            payload.Value = $$"""{"n":-{{i}}}""";
            cmd.ExecuteNonQuery();
        }

        using (var hasAnchorTable = conn.CreateCommand())
        {
            hasAnchorTable.Transaction = transaction;
            // One count over sqlite_master: 1 when migration #8's chain_head table exists, else 0.
            hasAnchorTable.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'chain_head';";
            if ((long)hasAnchorTable.ExecuteScalar()! == 1)
                AnchorPreChainHead(conn, transaction);
        }

        transaction.Commit();
    }

    // Writes the unkeyed anchor of the log's head, the last pre-chain row, which anchors as genesis (ADR-0025).
    private static void AnchorPreChainHead(SqliteConnection conn, SqliteTransaction transaction)
    {
        using var head = conn.CreateCommand();
        head.Transaction = transaction;
        // The newest sequence: the pre-chain rows just inserted took the highest ones.
        head.CommandText = "SELECT MAX(sequence) FROM events;";
        var headSequence = (long)head.ExecuteScalar()!;

        using var anchor = conn.CreateCommand();
        anchor.Transaction = transaction;
        // The single anchor row (id = 1), written or replaced.
        anchor.CommandText =
            "INSERT INTO chain_head (id, head_sequence, head_anchor) VALUES (1, $seq, $anchor) " +
            "ON CONFLICT (id) DO UPDATE SET head_sequence = $seq, head_anchor = $anchor;";
        anchor.Parameters.AddWithValue("$seq", headSequence);
        anchor.Parameters.AddWithValue("$anchor", ChainHash.ComputeHeadAnchor(null, headSequence, ChainHash.Genesis));
        anchor.ExecuteNonQuery();
    }

    /// <summary>
    /// Run <c>EXPLAIN QUERY PLAN</c> for <paramref name="sql"/> and return the planner's <c>detail</c> lines
    /// (e.g. "SEARCH events USING INDEX ix_events_stream (stream_id=?)"). Used to PROVE a read is index-served —
    /// that it never degrades to a full table scan or a temp-b-tree sort (ADR-0077). Binds the same named
    /// parameters the real query uses so the plan reflects the real statement.
    /// </summary>
    internal static IReadOnlyList<string> ExplainQueryPlan(SqliteConnectionFactory factory, string sql, params (string Name, object Value)[] parameters)
    {
        using var conn = factory.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        using var reader = cmd.ExecuteReader();
        var detail = reader.GetOrdinal("detail"); // EXPLAIN QUERY PLAN columns: id, parent, notused, detail
        var lines = new List<string>();
        while (reader.Read())
            lines.Add(reader.GetString(detail));
        return lines;
    }

    /// <summary>
    /// Run a single-value PRAGMA (for example <c>PRAGMA synchronous;</c>) on a freshly opened connection and return its
    /// value as an integer. The factory applies its per-connection pragmas on open, so this reads what every
    /// connection the store opens is configured with.
    /// </summary>
    internal static long PragmaInt64(SqliteConnectionFactory factory, string pragma) =>
        Convert.ToInt64(PragmaScalar(factory, pragma), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Run a single-value PRAGMA (for example <c>PRAGMA journal_mode;</c>) on a freshly opened connection and return its
    /// value as text. Throws when the PRAGMA returns no row, so a PRAGMA the build does not know fails loudly instead
    /// of reading as an empty value.
    /// </summary>
    internal static string PragmaText(SqliteConnectionFactory factory, string pragma) =>
        Convert.ToString(PragmaScalar(factory, pragma), System.Globalization.CultureInfo.InvariantCulture)!;

    private static object PragmaScalar(SqliteConnectionFactory factory, string pragma)
    {
        using var conn = factory.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = pragma;
        // ExecuteScalar returns null when the statement yields no row (an unknown PRAGMA is a silent no-op in SQLite).
        return cmd.ExecuteScalar()
            ?? throw new InvalidOperationException($"'{pragma}' returned no row; the PRAGMA is unknown to this SQLite build.");
    }

    /// <summary>Read <c>PRAGMA user_version</c> — the migrator's schema-version cursor.</summary>
    internal static int ReadUserVersion(SqliteConnectionFactory factory)
    {
        using var conn = factory.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>True when a table of the given name exists (used to assert a rolled-back CREATE TABLE).</summary>
    internal static bool TableExists(SqliteConnectionFactory factory, string table)
    {
        using var conn = factory.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
        cmd.Parameters.AddWithValue("$name", table);
        return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0;
    }

    /// <summary>Read the raw stored payload BLOB for a sequence (the AES-GCM / zstd bytes, not the plaintext).</summary>
    internal static byte[] ReadPayloadBlob(SqliteConnectionFactory factory, long sequence)
    {
        using var conn = factory.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload FROM events WHERE sequence = $s";
        cmd.Parameters.AddWithValue("$s", sequence);
        return cmd.ExecuteScalar() as byte[]
            ?? throw new InvalidOperationException(
                $"Row {sequence} payload is not a BLOB — is payload encryption/compression actually enabled?");
    }

    /// <summary>Overwrite the stored payload BLOB for a sequence with corrupted bytes.</summary>
    internal static void WritePayloadBlob(SqliteConnectionFactory factory, long sequence, byte[] blob)
    {
        using var conn = factory.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE events SET payload = $p WHERE sequence = $s";
        cmd.Parameters.AddWithValue("$p", blob);
        cmd.Parameters.AddWithValue("$s", sequence);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Overwrite a row's stored chain-hash bytes out of band (the head-rewrite attack on the chain hash).</summary>
    internal static void WriteChainHash(SqliteConnectionFactory factory, long sequence, byte[] hash)
    {
        using var conn = factory.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE events SET chain_hash = $h WHERE sequence = $s";
        cmd.Parameters.AddWithValue("$h", hash);
        cmd.Parameters.AddWithValue("$s", sequence);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Read each row's stored tamper-evident chain hash (ADR-0017) as lowercase hex, in sequence order
    /// (a NULL pre-chain hash reads as "(null)"). Used by the cross-platform determinism golden: an
    /// unencrypted run's chain hashes are reproducible by construction (big-endian + UTF-8 + length-prefixed
    /// canonical encoding), so they must be byte-identical on Windows, macOS and Linux.
    /// </summary>
    internal static IReadOnlyList<string> ReadChainHashesHex(SqliteConnectionFactory factory)
    {
        using var conn = factory.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT chain_hash FROM events ORDER BY sequence";
        using var reader = cmd.ExecuteReader();
        var hashes = new List<string>();
        while (reader.Read())
            hashes.Add(reader.IsDBNull(0) ? "(null)" : Convert.ToHexString((byte[])reader[0]).ToLowerInvariant());
        return hashes;
    }

    /// <summary>Read the per-row payload codec marker (0 = verbatim TEXT; otherwise the codec's published id).</summary>
    internal static long ReadPayloadCodec(SqliteConnectionFactory factory, long sequence)
    {
        using var conn = factory.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload_codec FROM events WHERE sequence = $s";
        cmd.Parameters.AddWithValue("$s", sequence);
        return (long)cmd.ExecuteScalar()!;
    }

    /// <summary>Overwrite a row's payload codec marker — used to manufacture a legacy (pre-AAD) row from a current one.</summary>
    internal static void SetPayloadCodec(SqliteConnectionFactory factory, long sequence, long codec)
    {
        using var conn = factory.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE events SET payload_codec = $c WHERE sequence = $s";
        cmd.Parameters.AddWithValue("$c", codec);
        cmd.Parameters.AddWithValue("$s", sequence);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Read a stream's wrapped (master-key-encrypted) data-key blob from the stream_keys table (ADR-0018).</summary>
    internal static byte[] ReadWrappedKey(SqliteConnectionFactory factory, string scope)
    {
        using var conn = factory.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT wrapped_key FROM stream_keys WHERE scope = $scope";
        cmd.Parameters.AddWithValue("$scope", scope);
        return cmd.ExecuteScalar() as byte[]
            ?? throw new InvalidOperationException($"No wrapped key for scope '{scope}' (or it is a shredded tombstone).");
    }

    /// <summary>Overwrite a scope's wrapped data-key blob out of band — the wrapped-key transplant attack (ADR-0069).</summary>
    internal static void WriteWrappedKey(SqliteConnectionFactory factory, string scope, byte[] wrapped)
    {
        using var conn = factory.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE stream_keys SET wrapped_key = $w WHERE scope = $scope";
        cmd.Parameters.AddWithValue("$w", wrapped);
        cmd.Parameters.AddWithValue("$scope", scope);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Read a scope's wrapped-key format marker (ADR-0069/ADR-0061: 1 = legacy empty-AAD, 2 = scope-AAD, 3 = KEK double-wrap).</summary>
    internal static long ReadWrapCodec(SqliteConnectionFactory factory, string scope)
    {
        using var conn = factory.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT wrap_codec FROM stream_keys WHERE scope = $scope";
        cmd.Parameters.AddWithValue("$scope", scope);
        return (long)cmd.ExecuteScalar()!;
    }

    /// <summary>Overwrite a scope's wrap_codec marker — used to manufacture a legacy (marker-1, empty-AAD) wrapped key from a current one.</summary>
    internal static void SetWrapCodec(SqliteConnectionFactory factory, string scope, long wrapCodec)
    {
        using var conn = factory.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE stream_keys SET wrap_codec = $c WHERE scope = $scope";
        cmd.Parameters.AddWithValue("$c", wrapCodec);
        cmd.Parameters.AddWithValue("$scope", scope);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Read the committed head-anchor row (ADR-0025) — the (head_sequence, head_anchor MAC) pair the store
    /// re-commits on every append. Used by the VerifyHead battery to flip anchor bytes / roll the sequence
    /// back out of band and prove the O(1) check fails closed. Throws when the single-row table is empty.
    /// </summary>
    internal static (long Sequence, byte[] Anchor) ReadHeadAnchor(SqliteConnectionFactory factory)
    {
        using var conn = factory.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT head_sequence, head_anchor FROM chain_head WHERE id = 1;";
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            throw new InvalidOperationException("chain_head has no anchor row (id = 1).");
        return (reader.GetInt64(0), (byte[])reader[1]);
    }

    /// <summary>Overwrite the committed head-anchor row's MAC blob out of band (the anchor-tamper attack).</summary>
    internal static void WriteHeadAnchorBlob(SqliteConnectionFactory factory, byte[] anchor)
    {
        using var conn = factory.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE chain_head SET head_anchor = $a WHERE id = 1;";
        cmd.Parameters.AddWithValue("$a", anchor);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Roll the committed head-anchor row back to an earlier (sequence, MAC) pair (the anchor-rollback attack).</summary>
    internal static void WriteHeadAnchor(SqliteConnectionFactory factory, long headSequence, byte[] anchor)
    {
        using var conn = factory.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE chain_head SET head_sequence = $s, head_anchor = $a WHERE id = 1;";
        cmd.Parameters.AddWithValue("$s", headSequence);
        cmd.Parameters.AddWithValue("$a", anchor);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// A stable rendering of every row of every user table (each table in <c>sqlite_master</c> whose name does not start
    /// with <c>sqlite_</c>), for the no-writes battery: it snapshots this before and after a read-only call and asserts
    /// the two are identical, so a write that leaves a changed row in a user table (a stray UPDATE or INSERT, an anchor
    /// re-commit, a key row, a re-chain marker) changes it. Each value carries its SQLite storage class, so a NULL, an
    /// integer and a text "1" differ; rows are sorted, so the order a table returns them in does not matter.
    /// It does NOT see SQLite's own tables (<c>sqlite_sequence</c>, <c>sqlite_stat*</c>), <c>PRAGMA user_version</c>,
    /// schema objects (a created or dropped index, view or trigger), or a change that was made and then undone; a caller
    /// that must rule those out also compares <c>PRAGMA data_version</c> on a connection held open across the call, as
    /// <c>VerifyHeadNoWriteTests</c> does.
    /// </summary>
    internal static string LogicalStateChecksum(SqliteConnectionFactory factory)
    {
        using var conn = factory.Open();
        var tables = new List<string>();
        using (var list = conn.CreateCommand())
        {
            // Every user table; sqlite_% are SQLite's own bookkeeping (sequence counters, statistics).
            list.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;";
            using var reader = list.ExecuteReader();
            while (reader.Read())
                tables.Add(reader.GetString(0));
        }

        var builder = new System.Text.StringBuilder();
        foreach (var table in tables)
        {
            var rows = new List<string>();
            using var select = conn.CreateCommand();
            // The name comes from sqlite_master, not from input; it is quoted so any legal identifier works.
            select.CommandText = $"SELECT * FROM \"{table.Replace("\"", "\"\"", StringComparison.Ordinal)}\";";
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                var row = new System.Text.StringBuilder();
                for (var i = 0; i < reader.FieldCount; i++)
                    row.Append(reader.GetName(i)).Append('=').Append(Render(reader.GetValue(i))).Append(';');
                rows.Add(row.ToString());
            }

            rows.Sort(StringComparer.Ordinal);
            builder.Append('[').Append(table).Append("]\n");
            foreach (var row in rows)
                builder.Append(row).Append('\n');
        }

        return builder.ToString();
    }

    private static string Render(object value) => value switch
    {
        DBNull => "null",
        long n => "i:" + n.ToString(System.Globalization.CultureInfo.InvariantCulture),
        double d => "f:" + d.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
        string s => "t:" + s,
        byte[] b => "b:" + Convert.ToHexString(b),
        _ => "?:" + Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
    };
}
