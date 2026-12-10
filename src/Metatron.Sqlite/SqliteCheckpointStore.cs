using System.Globalization;
using Metatron.Projections;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

/// <summary>
/// The SQLite-backed <see cref="ICheckpointStore"/> (Metatron ADR-0008). Checkpoints live in the
/// <c>checkpoints</c> table inside the same encrypted database file as the log (created by
/// <see cref="SqliteEventStore"/>'s migrations), so a projection's resume cursor is encrypted at rest and
/// travels with the database it indexes into. Thread-safe (ADR-0012): writes serialize through the owning
/// store's writer gate; reads run on per-operation read connections.
/// </summary>
public sealed class SqliteCheckpointStore : ICheckpointStore
{
    private readonly SqliteEventStore _store;

    /// <summary>Creates a checkpoint store over <paramref name="store"/>'s database and connections.</summary>
    public SqliteCheckpointStore(SqliteEventStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <inheritdoc/>
    public long GetPosition(string projectionName)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);

        return _store.ExecuteRead(connection =>
        {
            using var cmd = connection.CreateCommand();
            // Single-row primary-key lookup; no row yields a null scalar → 0 ("never checkpointed").
            cmd.CommandText = "SELECT position FROM checkpoints WHERE name = $name;";
            cmd.Parameters.AddWithValue("$name", projectionName);
            var result = cmd.ExecuteScalar();
            return result is null ? 0L : Convert.ToInt64(result, CultureInfo.InvariantCulture);
        });
    }

    /// <inheritdoc/>
    public void SetPosition(string projectionName, long position)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);
        ArgumentOutOfRangeException.ThrowIfNegative(position);

        // No caller transaction: SetPositionInTransaction's own command runs in the writer gate's ambient
        // autocommit connection, one statement being its own implicit transaction.
        _store.ExecuteProjectionWrite(connection =>
        {
            SetPositionInTransaction(connection, transaction: null, projectionName, position);
            return true;
        });
    }

    // Advances the checkpoint on a caller-provided connection, optionally inside a caller-provided transaction
    // so the cursor commits atomically with the consumer's read-model writes in one transaction (ADR-0065
    // transactional checkpoint). It does not take the writer gate or open its own transaction — the caller
    // (SetPosition, or SqliteTransactionalProjectionPump, which already holds the gate via ExecuteProjectionWrite and
    // owns the transaction) does that; re-entering either here would be wrong. A null transaction is the
    // single-statement case: the command runs in the connection's own autocommit transaction.
    internal static void SetPositionInTransaction(SqliteConnection connection, SqliteTransaction? transaction, string projectionName, long position)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        // Upsert: the checkpoint is a replaceable cursor, not history — overwriting is the whole point,
        // unlike the append-only events table.
        cmd.CommandText =
            """
            INSERT INTO checkpoints (name, position)
            VALUES ($name, $position)
            ON CONFLICT (name) DO UPDATE SET position = excluded.position;
            """;
        cmd.Parameters.AddWithValue("$name", projectionName);
        cmd.Parameters.AddWithValue("$position", position);
        cmd.ExecuteNonQuery();
    }
}
