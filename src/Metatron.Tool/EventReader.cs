using System.Globalization;
using System.Text;
using Metatron.Sqlite;
using Microsoft.Data.Sqlite;

namespace Metatron.Tool;

/// <summary>
/// The tool's own read-only row mapper. It deliberately does not reuse <c>SqliteEventStore</c> (whose
/// constructor applies migrations — a write this inspector must never make) and maps columns by name,
/// so databases from any schema age open cleanly: a pre-ADR-0011 file simply has no causality columns
/// and reads back nulls. Payload decode reads the store's own markers as <see cref="PayloadCodecMarker.Classify"/>
/// names them: a verbatim payload is TEXT, a zstd payload a BLOB decoded by the same <see cref="ZstdPayloadCodec"/>
/// (which never produces more than a stored value can hold), an encrypted payload shows as
/// <see cref="EncryptedPlaceholder"/>, and a payload of a consumer's own codec, which this tool does not have, shows as
/// <see cref="CustomCodecPlaceholder"/>.
/// <para>
/// SQLite does not enforce a column's type, so an edit outside the store can leave a value the store never writes:
/// a NULL, an integer too large for its field, a timestamp that does not parse, a codec marker no Metatron writer
/// stores, or a payload that
/// does not decode.
/// </para>
/// </summary>
internal static class EventReader
{
    /// <summary>What encrypted payloads (ADR-0018 codecs 2/3, ADR-0036 AAD-bound 4/5, ADR-0103 key-scoped 256/257) render as — the keyless tool cannot decrypt them.</summary>
    internal const string EncryptedPlaceholder = """{"metatron.encrypted":true}""";

    /// <summary>
    /// What a payload a consumer's own codec stored (<see cref="StoredPayloadKind.Custom"/>) renders as: the tool has no
    /// codec but its own, so it names the marker and shows nothing of the bytes.
    /// </summary>
    internal static string CustomCodecPlaceholder(long codec) =>
        string.Create(CultureInfo.InvariantCulture, $$"""{"metatron.custom-codec":{{codec}}}""");

    internal static List<EventEnvelope> Read(SqliteConnection connection, long afterSequence, long limit, string? streamId)
    {
        using var cmd = connection.CreateCommand();
        // SELECT * + name-based mapping tolerates old schemas; ORDER BY sequence keeps replay order.
        cmd.CommandText = streamId is null
            ? "SELECT * FROM events WHERE sequence > $after ORDER BY sequence ASC LIMIT $limit;"
            : "SELECT * FROM events WHERE stream_id = $stream AND sequence > $after ORDER BY sequence ASC LIMIT $limit;";
        cmd.Parameters.AddWithValue("$after", afterSequence);
        cmd.Parameters.AddWithValue("$limit", limit);
        if (streamId is not null)
            cmd.Parameters.AddWithValue("$stream", streamId);
        return [.. MapAll(cmd, tally: null)];
    }

    internal static List<EventEnvelope> ReadLatest(SqliteConnection connection, long count, string? streamId)
    {
        using var cmd = connection.CreateCommand();
        // The newest N (of one stream, when given) walking the sequence index backwards, re-sorted ascending for
        // display.
        cmd.CommandText = streamId is null
            ? "SELECT * FROM (SELECT * FROM events ORDER BY sequence DESC LIMIT $count) ORDER BY sequence ASC;"
            : "SELECT * FROM (SELECT * FROM events WHERE stream_id = $stream ORDER BY sequence DESC LIMIT $count) ORDER BY sequence ASC;";
        cmd.Parameters.AddWithValue("$count", count);
        if (streamId is not null)
            cmd.Parameters.AddWithValue("$stream", streamId);
        return [.. MapAll(cmd, tally: null)];
    }

    // True when the log holds at least one event of the stream.
    internal static bool StreamExists(SqliteConnection connection, string streamId)
    {
        using var cmd = connection.CreateCommand();
        // One integer, 1 or 0: EXISTS stops at the first matching row, which the (stream_id, sequence) index finds.
        cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM events WHERE stream_id = $stream);";
        cmd.Parameters.AddWithValue("$stream", streamId);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    // Every event in sequence order, read one row at a time, so an export never holds the whole log in memory. Each row
    // whose payload is shown as a placeholder is counted in `tally`, so the export can say how many there were.
    internal static IEnumerable<EventEnvelope> ReadAll(SqliteConnection connection, PlaceholderTally tally)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM events ORDER BY sequence ASC;";
        foreach (var @event in MapAll(cmd, tally))
            yield return @event;
    }

    internal static (long Count, long Lowest, long Highest) Counts(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        // One row: the event count and the retained sequence range. MIN/MAX over an empty table are NULL, so
        // COALESCE turns them into 0 for an empty log.
        cmd.CommandText = "SELECT COUNT(*), COALESCE(MIN(sequence), 0), COALESCE(MAX(sequence), 0) FROM events;";
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    internal static List<(string StreamId, long Count, long PayloadBytes)> StreamSizes(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        // Same shape as the maintenance door's GetStreamSizes: stored (post-codec) byte counts. CAST to BLOB so a verbatim
        // TEXT payload counts its UTF-8 bytes, not its characters.
        cmd.CommandText =
            """
            SELECT stream_id, COUNT(*), COALESCE(SUM(LENGTH(CAST(payload AS BLOB))), 0)
            FROM events GROUP BY stream_id ORDER BY stream_id ASC;
            """;
        var sizes = new List<(string, long, long)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            // GROUP BY collects every NULL stream_id into one group, so the rows cannot be named individually here;
            // `inspect` or `verify` names them.
            if (reader.IsDBNull(0))
            {
                throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture,
                    $"{reader.GetInt64(1)} event(s) have a NULL stream_id, which the store never writes: the events table was altered outside Metatron."));
            }

            sizes.Add((reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
        }

        return sizes;
    }

    internal static long ScalarLong(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Maps every row through the same mapper <c>inspect</c> and <c>export</c> read with, and returns one problem line
    /// per row it refuses, so <c>verify</c> reports every row the reading verbs would refuse, whatever the state of the
    /// chain: a pre-chain row and a log with no chain at all are never framed by the chain walk. An encrypted row
    /// decodes to <see cref="EncryptedPlaceholder"/>: its content cannot be checked without the consumer's keys, and
    /// the chain walk still authenticates its stored bytes.
    /// </summary>
    internal static List<string> CheckRows(SqliteConnection connection)
    {
        var problems = new List<string>();
        using var cmd = connection.CreateCommand();
        // Every row, in order, so a problem list reads in sequence order.
        cmd.CommandText = "SELECT * FROM events ORDER BY sequence ASC;";
        using var reader = cmd.ExecuteReader();
        var columns = ColumnMap(reader);
        while (reader.Read())
        {
            try
            {
                _ = Map(reader, columns, tally: null);
            }
            catch (InvalidDataException ex)
            {
                problems.Add(ex.Message);
            }
        }

        return problems;
    }

    internal static Dictionary<string, int> ColumnMap(SqliteDataReader reader)
    {
        var map = new Dictionary<string, int>(reader.FieldCount, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < reader.FieldCount; i++)
            map[reader.GetName(i)] = i;
        return map;
    }

    // The row's sequence. It is the table's INTEGER PRIMARY KEY in every schema the store writes, so it is never NULL
    // there; a table rebuilt outside the store can lose that guarantee.
    internal static long Sequence(SqliteDataReader reader, Dictionary<string, int> columns)
    {
        var ordinal = columns["sequence"];
        return reader.IsDBNull(ordinal)
            ? throw new InvalidDataException("An event has a NULL sequence, which the store never writes: the events table was altered outside Metatron.")
            : reader.GetInt64(ordinal);
    }

    // A column every schema has and the store always writes as TEXT. The reader renders a stored number as its text,
    // as the store's own reader does, so only a NULL is damage here.
    internal static string RequiredText(SqliteDataReader reader, Dictionary<string, int> columns, string name, long sequence)
    {
        var ordinal = columns[name];
        return reader.IsDBNull(ordinal) ? throw NullColumn(name, sequence) : reader.GetString(ordinal);
    }

    // The schema_version column: the store writes an Int32, but SQLite stores any 64-bit integer the column is given.
    internal static int SchemaVersion(SqliteDataReader reader, Dictionary<string, int> columns, long sequence)
    {
        var ordinal = columns["schema_version"];
        if (reader.IsDBNull(ordinal))
            throw NullColumn("schema_version", sequence);
        var stored = reader.GetInt64(ordinal);
        return stored is >= int.MinValue and <= int.MaxValue
            ? (int)stored
            : throw DamagedRow(sequence, string.Create(CultureInfo.InvariantCulture, $"a schema_version of {stored}, outside the 32-bit range of the field"));
    }

    // The payload_codec column, or 0 for a schema older than the codec column (ADR-0007), where every payload is TEXT.
    internal static long PayloadCodec(SqliteDataReader reader, Dictionary<string, int> columns, long sequence)
    {
        if (!columns.TryGetValue("payload_codec", out var ordinal))
            return PayloadCodecMarker.Verbatim;
        return reader.IsDBNull(ordinal) ? throw NullColumn("payload_codec", sequence) : reader.GetInt64(ordinal);
    }

    // The payload exactly as stored: TEXT becomes its UTF-8 bytes and a BLOB stays raw, which is how the chain frames
    // it (ADR-0017). Never decoded.
    internal static byte[] StoredPayload(SqliteDataReader reader, Dictionary<string, int> columns, long sequence)
    {
        var ordinal = columns["payload"];
        if (reader.IsDBNull(ordinal))
            throw NullColumn("payload", sequence);
        return reader.GetValue(ordinal) is byte[] blob ? blob : Encoding.UTF8.GetBytes(reader.GetString(ordinal));
    }

    internal static string? OptionalText(SqliteDataReader reader, Dictionary<string, int> columns, string name) =>
        columns.TryGetValue(name, out var ordinal) && !reader.IsDBNull(ordinal) ? reader.GetString(ordinal) : null;

    private static InvalidDataException NullColumn(string column, long sequence) =>
        DamagedRow(sequence, $"a NULL {column}");

    private static InvalidDataException DamagedRow(long sequence, string detail, Exception? cause = null) => new(
        string.Create(CultureInfo.InvariantCulture,
            $"The event at sequence {sequence} holds {detail}. The store never writes that, so the row was altered outside Metatron."),
        cause);

    private static IEnumerable<EventEnvelope> MapAll(SqliteCommand cmd, PlaceholderTally? tally)
    {
        using var reader = cmd.ExecuteReader();
        var columns = ColumnMap(reader);
        while (reader.Read())
            yield return Map(reader, columns, tally);
    }

    private static EventEnvelope Map(SqliteDataReader reader, Dictionary<string, int> columns, PlaceholderTally? tally)
    {
        var sequence = Sequence(reader, columns);
        return new EventEnvelope
        {
            Sequence = sequence,
            Id = RequiredText(reader, columns, "id", sequence),
            OccurredAt = OccurredAt(reader, columns, sequence),
            StreamId = RequiredText(reader, columns, "stream_id", sequence),
            Kind = RequiredText(reader, columns, "kind", sequence),
            Payload = DecodePayload(reader, columns, sequence, tally),
            SchemaVersion = SchemaVersion(reader, columns, sequence),
            CorrelationId = OptionalText(reader, columns, "correlation_id"),
            CausationId = OptionalText(reader, columns, "causation_id"),
            Metadata = OptionalText(reader, columns, "metadata"),
        };
    }

    private static DateTimeOffset OccurredAt(SqliteDataReader reader, Dictionary<string, int> columns, long sequence)
    {
        var stored = RequiredText(reader, columns, "occurred_at", sequence);
        try
        {
            return SqliteEventStore.ParseStoredInstant(stored);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentOutOfRangeException)
        {
            // FormatException: the text is not a timestamp. ArgumentOutOfRangeException: it is one, but its offset
            // moves it outside the range a DateTimeOffset can hold.
            throw DamagedRow(sequence, $"an occurred_at of '{stored}', which is not a timestamp", ex);
        }
    }

    private static string DecodePayload(SqliteDataReader reader, Dictionary<string, int> columns, long sequence, PlaceholderTally? tally)
    {
        var codec = PayloadCodec(reader, columns, sequence);
        var ordinal = columns["payload"];
        if (reader.IsDBNull(ordinal))
            throw NullColumn("payload", sequence);
        var kind = PayloadCodecMarker.Classify(codec);
        switch (kind)
        {
            case StoredPayloadKind.Verbatim:
                return reader.GetString(ordinal);
            case StoredPayloadKind.Zstd:
                try
                {
                    return Encoding.UTF8.GetString(new ZstdPayloadCodec().Decode(reader.GetFieldValue<byte[]>(ordinal)));
                }
                catch (InvalidDataException ex)
                {
                    throw new InvalidDataException(
                        string.Create(CultureInfo.InvariantCulture, $"The payload at sequence {sequence} does not decode: {ex.Message}"), ex);
                }

            // Crypto-shredding codecs (ADR-0018 plain, ADR-0036 stream_id-AAD-bound, ADR-0103 key-scoped): the data
            // keys live with the consumer, not this tool, so the row renders as a loud, documented placeholder rather
            // than refusing the whole inspection.
            case StoredPayloadKind.Encrypted:
                tally?.Count();
                return EncryptedPlaceholder;

            // A consumer's own codec: the consumer holds it, not this tool. The marker is one the store writes, so the
            // row is not damage; it renders as a placeholder that names the marker.
            case StoredPayloadKind.Custom:
                tally?.Count();
                return CustomCodecPlaceholder(codec);

            // A marker no Metatron writer stores is damage, or a row from a newer Metatron than this tool.
            case StoredPayloadKind.Unknown:
                throw new InvalidDataException(
                    string.Create(CultureInfo.InvariantCulture,
                        $"The event at sequence {sequence} uses payload codec {codec}, which this tool does not know ")
                    + string.Create(CultureInfo.InvariantCulture,
                        $"({PayloadCodecMarker.Verbatim} = verbatim, {PayloadCodecMarker.Zstd} = zstd, ")
                    + string.Create(CultureInfo.InvariantCulture,
                        $"{PayloadCodecMarker.EncryptedVerbatim} to {PayloadCodecMarker.EncryptedCompressedAad}, ")
                    + string.Create(CultureInfo.InvariantCulture,
                        $"{PayloadCodecMarker.EncryptedVerbatimLabelled} and {PayloadCodecMarker.EncryptedCompressedLabelled} = encrypted, ")
                    + string.Create(CultureInfo.InvariantCulture,
                        $"{PayloadCodecMarker.FirstCustom} to {PayloadCodecMarker.LastCustom} = a consumer's own codec): ")
                    + "the row was altered outside Metatron, or a newer Metatron wrote it.");
            default:
                throw new InvalidOperationException($"PayloadCodecMarker.Classify returned {kind}, which this switch does not name.");
        }
    }
}

/// <summary>Counts the rows whose payload <see cref="EventReader.ReadAll"/> shows as a placeholder.</summary>
internal sealed class PlaceholderTally
{
    /// <summary>How many rows were shown as a placeholder so far.</summary>
    internal long Rows { get; private set; }

    /// <summary>Counts one more row shown as a placeholder.</summary>
    internal void Count() => Rows++;
}
