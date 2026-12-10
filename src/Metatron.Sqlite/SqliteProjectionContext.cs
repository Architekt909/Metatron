using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

/// <summary>
/// The write context handed to a co-located transactional projection's apply callback (Metatron ADR-0065). It
/// carries the same connection and transaction that <see cref="SqliteTransactionalProjectionPump"/> uses to
/// advance the checkpoint, so the projection's read-model write and the checkpoint advance commit (or roll
/// back) as one SQLite transaction — genuine exactly-once processing for a read model co-located in Metatron's
/// database. Issue every read-model statement through <see cref="Command"/>; do not commit, roll back, or
/// dispose the transaction yourself — the pump owns its lifetime.
/// </summary>
public sealed class SqliteProjectionContext
{
    private readonly SqliteConnection _connection;
    private readonly SqliteTransaction _transaction;

    // Constructed only by the pump, once per page-transaction.
    internal SqliteProjectionContext(SqliteConnection connection, SqliteTransaction transaction)
    {
        _connection = connection;
        _transaction = transaction;
    }

    /// <summary>
    /// Creates a command on the pump's connection, already enlisted in the pump's transaction. Set its
    /// <see cref="SqliteCommand.CommandText"/> and parameters and execute it; the write commits atomically with
    /// the checkpoint advance (Metatron ADR-0065). Dispose it (a <c>using</c> declaration) when done. Call this
    /// as many times as the apply needs — every command shares the one transaction.
    /// </summary>
    /// <returns>A command bound to the pump's transaction.</returns>
    public SqliteCommand Command()
    {
        var cmd = _connection.CreateCommand();
        cmd.Transaction = _transaction;
        return cmd;
    }
}
