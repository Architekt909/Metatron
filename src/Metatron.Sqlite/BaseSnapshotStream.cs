using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

/// <summary>
/// A read-transaction-pinned, off-gate readable view of the raw <c>.db</c> for streaming as a durable
/// replication generation base (Metatron ADR-0072). The pump streams <see cref="Stream"/> to the sink and
/// then disposes this — so the pinning read transaction is held for the <b>full</b> base read (never released
/// between chunks). That pin is the safety mechanism: it keeps a consistent WAL snapshot while appends flow
/// concurrently, so a checkpoint cannot truncate or advance the <c>-wal</c> under the copy. Streaming the raw
/// bytes (not a logical copy) preserves the source's ChaCha20 KDF salt, so the <c>-wal</c> frames shipped after
/// this base decrypt against it on restore. The bytes come through SQLite's own file layer
/// (<see cref="DatabaseFileStream"/>, ADR-0097), so closing the reader never releases a lock the process holds on
/// the file.
/// </summary>
/// <remarks>
/// The pin is null in the Exclusive / single-connection profile (a second connection cannot open); there the
/// writer's exclusive lock plus the sole-checkpointer invariant keep the raw file stable instead.
/// </remarks>
internal sealed class BaseSnapshotStream(DatabaseFileStream file, SqliteTransaction? pin, SqliteConnection? pinConnection)
    : IDisposable
{
    /// <summary>The raw <c>.db</c> bytes from offset 0 to end. The caller copies it and does not dispose it directly.</summary>
    public Stream Stream => file;

    public void Dispose()
    {
        // Close the reader, then release the pinning read transaction (its Dispose rolls back — it is read-only,
        // so there is no write intent) and the connection that held it. SQLite's unix layer keeps the reader's
        // descriptor open while the pin (or any other connection) still holds a lock, so the order is safe either way.
        file.Dispose();
        pin?.Dispose();
        pinConnection?.Dispose();
    }
}
