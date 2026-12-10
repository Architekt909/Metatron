using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

// What the durable-replication pump (ADR-0029) needs from the store: its health surface, the base snapshot, and
// the -wal reads and checkpoint taken under the write gate.
public sealed partial class SqliteEventStore
{
    // The background durable-replication pump (ADR-0029), or null. Exposed for the health surface (ADR-0030) + tests.
    internal WalReplicationPump? ReplicationPump => _replicationPump;

    /// <summary>
    /// A read-only snapshot of durable-replication health (Metatron ADR-0030): the durable vs local sequence,
    /// the lag, and any pump fault. Returns <see langword="null"/> when no
    /// <see cref="SqliteDatabaseOptions.ReplicationSink"/> is configured (replication is off), so a caller never
    /// mistakes "not replicating" for "caught up". It also answers once the store has begun to close and after it is
    /// closed, from what the store recorded, with <see cref="ReplicationStatus.LastSequence"/> the highest head the store
    /// read.
    /// </summary>
    public ReplicationStatus? GetReplicationStatus()
    {
        if (_replicationPump is null)
            return null;

        // The durable position first, then the head: a pass that moves the durable position between the two reads moves it
        // to a head the pump captured before the second read.
        var durable = _replicationPump.DurableSequence;
        var (head, headReadFailure) = HeadForStatus(_replicationPump);
        var fault = _replicationPump.Faulted;
        var headReadText = headReadFailure is null
            ? null
            : $"The head sequence could not be read when the store closed ({headReadFailure.Message}), so LastSequence is the "
              + "last head the replication pump read and may be below the head of the file.";
        return new ReplicationStatus
        {
            DurableSequence = durable,
            LastSequence = head,
            IsFaulted = fault is not null || headReadFailure is not null,
            FaultMessage = (fault, headReadText) switch
            {
                (null, var readText) => readText,
                (_, null) => fault.Message,
                (_, _) => $"{fault.Message} {headReadText}",
            },
        };
    }

    // The head GetReplicationStatus reports, and the failed head read at close, if any. Until a close recorded its head it
    // is the live head. From then on it is read from fields with no connection: the head of the latest reading since the
    // close began, the read at close or a later pump capture (ReadCaptureHead), so after a healthy final flush it is the
    // head that flush made durable. When the read at close failed and no capture has run since, it is the head of the
    // pump's last capture. A live read that the close overtakes (the connection closed under it) answers the same way.
    private (long Head, SqliteException? ReadFailure) HeadForStatus(WalReplicationPump pump)
    {
        if (_headAtClose is { } recorded)
            return AtClose(recorded);

        try
        {
            return (LastSequence, null);
        }
        catch (ObjectDisposedException) when (_headAtClose is not null)
        {
            return AtClose(_headAtClose);
        }

        (long Head, SqliteException? ReadFailure) AtClose(HeadAtClose atClose) =>
            (atClose.Sequence ?? pump.LastCapturedHead, atClose.ReadFailure);
    }

    // True when a durable-replication pump is running. Space-reclaim maintenance (VACUUM + WAL truncation) must
    // refuse to run while it is, because resetting the WAL out from under the pump's offset accounting corrupts
    // the replica (ADR-0029).
    internal bool IsReplicating => _replicationPump is not null;

    // The database file the base snapshot and the -wal reads name. Not null on a store that replicates: the constructor
    // refuses replication for a database with no file. The reads exist for the replication pump.
    private string ReplicatedFile => DatabaseFile!;

    // --- Durable replication support (ADR-0029 / ADR-0072). The base snapshot is read OFF the write gate (the
    // raw .db is stable in WAL mode because appends touch only the -wal and the pump is the sole checkpointer),
    // streamed chunked. The -wal reads stay under the write gate so the tail is always at a commit boundary and
    // serializes correctly against a concurrent Dispose. ---

    // Opens a read-transaction-pinned, OFF-gate readable view of the raw .db to stream as a generation base
    // (ADR-0072 — supersedes the whole-file byte[] slurp of ADR-0059). Reading the RAW bytes preserves the
    // source's ChaCha20 KDF salt, so the -wal frames shipped after this base decrypt against it on restore (the
    // load-bearing invariant); a logical copy such as the SQLite Online Backup API would re-salt the file and
    // silently break that composition. No write-gate hold means appends are not frozen for the copy. A read
    // transaction on a separate connection pins a consistent WAL snapshot for the whole read (the caller holds
    // this object until the base has shipped, never releasing it between chunks), so a checkpoint cannot
    // truncate/advance the -wal under us. The Exclusive / single-connection profile (RequiresSingleConnection)
    // cannot pin a read transaction on a second connection, so it relies on the writer's exclusive lock barring any
    // other process plus the sole-checkpointer invariant; it keeps the no-LOH and no-torn wins but forfeits the
    // no-freeze win. (The byte reader below is a second connection, but it runs no statement and takes no lock.)
    // The bytes are read through SQLite's own file layer, never a descriptor of the store's own (ADR-0097): on Linux
    // and macOS closing that descriptor would release every lock this process holds on the file.
    internal BaseSnapshotStream OpenBaseSnapshotStream()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        SqliteConnection? pinConnection = null;
        SqliteTransaction? pin = null;
        if (!_serializeReads)
        {
            pinConnection = _factory.Open();
            try
            {
                // BEGIN DEFERRED is lazy, so touch page 1 to acquire the WAL read snapshot NOW — that snapshot,
                // held until this object is disposed, is what bars a checkpoint from truncating the -wal mid-read.
                pin = pinConnection.BeginTransaction(deferred: true);
                using var cmd = pinConnection.CreateCommand();
                cmd.Transaction = pin;
                cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master;";
                cmd.ExecuteScalar();
            }
            catch
            {
                pin?.Dispose();
                pinConnection.Dispose();
                throw;
            }
        }

        // Raw .db bytes from offset 0, through an unkeyed, statement-free connection on SQLite's OS file layer
        // (DatabaseFileStream, ADR-0097). It opens after the pin, so its length is that of the pinned file. The caller
        // streams it into the sink in the sink's own bounded chunks and disposes the returned handle, which closes the
        // reader and releases the pinning read transaction.
        try
        {
            return new BaseSnapshotStream(DatabaseFileStream.Open(ReplicatedFile), pin, pinConnection);
        }
        catch
        {
            pin?.Dispose();
            pinConnection?.Dispose();
            throw;
        }
    }

    // Reads the head sequence and then the committed -wal tail past `cursor` (WalTail.Read), in one gate hold. The head
    // comes first: this store's writes wait for the gate, and a commit another store makes between the two reads only
    // adds bytes past that head, so the tail always covers every event up to HeadSequence (ADR-0030: the durable
    // position never overstates what was shipped). The -wal read is the one SQLite writes: it is named after the file
    // SQLite opened (DatabaseFile). Not refused once the store is closing: the pump's final flush reads through it.
    internal WalCapture ReadWalTailUnderGate(WalCursor cursor) => ExecuteOnWriterConnection(
        connection =>
        {
            var head = ReadCaptureHead(connection);
            BetweenHeadAndTailReadForTests?.Invoke();
            return new WalCapture(head, WalTail.Read(SqliteSidecar.WalPath(ReplicatedFile), cursor, AfterWalHeaderReadForTests));
        },
        refuseOnceClosing: false);

    // A pump capture's head read, under the write gate. Once a close has begun it also becomes the head the replication
    // status reports: it is read after the head at close (both under the gate), and the final flush's durable position
    // comes from it, so the status after a healthy final flush shows no lag even when a truncation lowered the head.
    private long ReadCaptureHead(SqliteConnection connection)
    {
        var head = ReadHeadSequence(connection);
        if (_headAtClose is { } atClose)
            _headAtClose = atClose with { Sequence = head };
        return head;
    }

    // The rotation primitive: in ONE gate hold, read the head sequence, then the committed -wal tail past `cursor`, then
    // checkpoint(TRUNCATE). So no committed frame can land between the read and the truncation. FullyCheckpointed is false
    // when another connection kept the checkpoint from truncating the -wal. The NEW generation's base is NOT read here:
    // after a successful checkpoint the .db is stable (only the pump checkpoints, serially; appends touch only the -wal),
    // so the pump streams it OFF the gate via OpenBaseSnapshotStream, keeping the whole-.db read out of the gate hold
    // (ADR-0072).
    internal (WalCapture Capture, bool FullyCheckpointed) CaptureRotationUnderGate(WalCursor cursor) => ExecuteOnWriterConnection(
        connection =>
        {
            var head = ReadCaptureHead(connection);
            BetweenHeadAndTailReadForTests?.Invoke();
            var tail = WalTail.Read(SqliteSidecar.WalPath(ReplicatedFile), cursor, AfterWalHeaderReadForTests);
            return (new WalCapture(head, tail), CheckpointTruncate(connection));
        },
        refuseOnceClosing: false);

    // A restart's checkpoint does not wait for readers: SQLite's busy handler would hold the write gate, and with it every
    // append and the close, for up to BusyTimeoutMs while a reader keeps the -wal from being truncated. A busy answer
    // comes back at once instead and the pump retries off the gate. Not refused once the store is closing, so the final
    // flush can still restart a generation.
    internal bool CheckpointUnderGate() => ExecuteOnWriterConnection(CheckpointTruncateWithoutWaiting, refuseOnceClosing: false);

    private static bool CheckpointTruncateWithoutWaiting(SqliteConnection connection)
    {
        // PRAGMA busy_timeout with no argument returns the connection's busy timeout in milliseconds, set again below.
        var busyTimeoutMs = Convert.ToInt64(ExecutePragmaScalar(connection, "PRAGMA busy_timeout;"), CultureInfo.InvariantCulture);
        // PRAGMA busy_timeout=0 turns SQLite's busy handler off, so a checkpoint a reader blocks reports busy at once.
        ExecutePragmaScalar(connection, "PRAGMA busy_timeout=0;");
        try
        {
            return CheckpointTruncate(connection);
        }
        finally
        {
            // The connection's own busy timeout again (a number this connection reported, so nothing is injected).
            ExecutePragmaScalar(connection, string.Create(CultureInfo.InvariantCulture, $"PRAGMA busy_timeout={busyTimeoutMs};"));
        }
    }

    private static object? ExecutePragmaScalar(SqliteConnection connection, string pragma)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = pragma;
        return cmd.ExecuteScalar();
    }

    // PRAGMA main.wal_checkpoint(TRUNCATE): copies the store's own WAL into its .db and, when no other connection holds
    // that WAL, truncates the -wal to empty. The "main" schema keeps a database the connection ATTACHed out of the
    // checkpoint: unqualified, the pragma checkpoints every attached database and reports busy for any of them. Returns
    // true when busy is 0 (also on a database that is not in WAL mode, which has nothing to truncate); false when no row
    // came back, or when busy is 1: another connection was reading the WAL or running its own checkpoint (the -wal is
    // left intact).
    internal static bool CheckpointTruncate(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA main.wal_checkpoint(TRUNCATE);";
        using var reader = cmd.ExecuteReader();
        // Columns: (busy, log, checkpointed). busy == 0 means the whole WAL was checkpointed and the file truncated.
        return reader.Read() && reader.GetInt64(0) == 0;
    }

    // CheckpointTruncate, after counting the frames the WAL holds: WalFrames is the frames in the log up to its last
    // commit when the count runs, 0 when there is no -wal. On a file only this connection has written, that is what SQLite's
    // WAL recovery took from the -wal when the connection opened (the frames up to the last commit whose checksums hold);
    // a write made since, by an OnConnectionOpened hook for example, adds its frames. The count comes from a PASSIVE checkpoint's log column: a TRUNCATE that succeeds resets the WAL header before it reports
    // (wal.c, walRestartHdr sets mxFrame to 0), so its own log column reads 0. A PASSIVE checkpoint copies frames into the
    // .db without waiting for any connection and never truncates, so the TRUNCATE after it still decides Complete.
    // The count and the fold are two statements, with no lock held between them, so call it only on a file no other
    // connection writes: a frame appended between the two is folded but not counted.
    internal static (bool Complete, long WalFrames) CheckpointTruncateCounted(SqliteConnection connection)
    {
        long walFrames;
        using (var count = connection.CreateCommand())
        {
            count.CommandText = "PRAGMA main.wal_checkpoint(PASSIVE);";
            using var reader = count.ExecuteReader();
            // Columns: (busy, log, checkpointed); log is -1 for a database not in WAL mode, which has no frames.
            walFrames = reader.Read() ? Math.Max(reader.GetInt64(1), 0) : 0;
        }

        return (CheckpointTruncate(connection), walFrames);
    }
}
