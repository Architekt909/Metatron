using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

// A stream's version (ADR-0013, ADR-0033, and ADR-0120 for the floor): its one read, and the write of the floor rows that read takes into account.
public sealed partial class SqliteEventStore
{
    // Returns one integer: the larger of the stream's head (MAX(sequence) over ix_events_stream's (stream_id, sequence)
    // prefix, an index-only search) and its floor row in stream_floors (a primary-key search), each COALESCEd to 0 when
    // it has no row. The two scalar subqueries run inside one statement, so both read the same snapshot.
    private const string StreamVersionQuery =
        """
        SELECT max(
            COALESCE((SELECT MAX(sequence) FROM events WHERE stream_id = $stream), 0),
            COALESCE((SELECT head_sequence FROM stream_floors WHERE stream_id = $stream), 0));
        """;

    // The stream's version on the given connection and transaction: the larger of the sequence of its last event and
    // its floor row; 0 when it has neither.
    internal static long ReadStreamVersion(SqliteConnection connection, SqliteTransaction? transaction, string streamId)
    {
        using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = StreamVersionQuery;
        read.Parameters.AddWithValue("$stream", streamId);
        return Convert.ToInt64(read.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // Writes, in the given transaction, the floor of each stream whose every event lies below keepFromSequence: its
    // last event's sequence. The transaction is required, so the floors commit or roll back with the rest of it.
    internal static void RecordStreamFloors(SqliteConnection connection, SqliteTransaction transaction, long keepFromSequence)
    {
        using var record = connection.CreateCommand();
        record.Transaction = transaction;
        // One set-based pass over ix_events_stream: GROUP BY stream_id with HAVING MAX(sequence) < $keep selects each
        // stream with no event at or above $keep, with its last sequence. A stream that has a floor row keeps the larger
        // of the two values, so the upsert never lowers a floor. `WHERE true` is kept on purpose: sqlite.org advises a
        // WHERE clause on every SELECT that feeds an upsert (lang_upsert.html, "Parsing Ambiguity"), because SQLite can
        // read an ON that follows the SELECT's FROM as a join constraint. Here the ON follows the HAVING, so the bundled
        // SQLite (3.53.0) parses this statement without the clause; the clause keeps it parseable if an edit drops the
        // GROUP BY.
        record.CommandText =
            """
            INSERT INTO stream_floors (stream_id, head_sequence)
            SELECT stream_id, MAX(sequence) FROM events WHERE true GROUP BY stream_id HAVING MAX(sequence) < $keep
            ON CONFLICT (stream_id) DO UPDATE SET head_sequence = max(head_sequence, excluded.head_sequence);
            """;
        record.Parameters.AddWithValue("$keep", keepFromSequence);
        record.ExecuteNonQuery();
    }
}
