using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

// Where work runs: the gated writer connection, per-operation read connections, the pinned read snapshot, the
// translation of terminal lock contention into StoreBusyException (ADR-0012, ADR-0062), and of a file access the
// operating system refused into a StoreFileAccessException that names the cause (ADR-0096, ADR-0098).
public sealed partial class SqliteEventStore
{
    // Throws when this store was opened with SqliteDatabaseOptions.ReadOnly. Every write path calls it before it does
    // anything else (ADR-0101): before arguments are encoded, a key is asked for, a callback runs or a file is created.
    internal void ThrowIfReadOnly()
    {
        if (_factory.ReadOnly)
            throw new StoreReadOnlyException(DataSource);
    }

    // Runs a write on the long-lived writer connection under the write gate. Refused on a read-only store (ADR-0101),
    // and refused once the store has begun to close, before `work` runs: a write committed after the replication pump's final flush would be
    // durable locally but missing from the replica (ADR-0043).
    internal T ExecuteWrite<T>(Func<SqliteConnection, T> work)
    {
        ThrowIfReadOnly();
        return ExecuteOnWriterConnection(work, refuseOnceClosing: true);
    }

    // Runs a projection's write on the long-lived writer connection under the write gate, refused on a read-only store
    // (ADR-0101) but not once the store has begun to close: a projection that a notifier callback runs while the close
    // drains it (ADR-0049) still records where it got to.
    internal T ExecuteProjectionWrite<T>(Func<SqliteConnection, T> work)
    {
        ThrowIfReadOnly();
        return ExecuteOnWriterConnection(work, refuseOnceClosing: false);
    }

    // Runs work on the long-lived writer connection under the write gate: the connection object is not thread-safe, so
    // every use of it is serialized here (ADR-0012). With refuseOnceClosing true, it throws ObjectDisposedException
    // before `work` once the store has begun to close; with it false, only once the store is closed.
    private T ExecuteOnWriterConnection<T>(Func<SqliteConnection, T> work, bool refuseOnceClosing)
    {
        try
        {
            lock (_writeGate)
            {
                // Inside the gate so it races correctly against a concurrent Dispose (which sets _closing and _disposed
                // under the same gate): callers see a typed ObjectDisposedException, never a half-disposed connection.
                if (refuseOnceClosing)
                    ThrowIfClosingOrDisposed();
                else
                    ObjectDisposedException.ThrowIf(_disposed, this);
                try
                {
                    return work(_writeConnection);
                }
                catch (SqliteException ex) when (IsLockContention(ex))
                {
                    throw ContentionTimeout(ex);
                }
            }
        }
        catch (SqliteException ex) when (FileAccessFailure.MayBeRefusedAccess(ex))
        {
            // Outside the gate: naming a refused access may read the whole file, and no writer should wait on that.
            if (RefusedAccess(ex) is { } refused)
                throw refused;
            throw;
        }
    }

    // The typed, actionable StoreFileAccessException (an IOException) for an operation the operating system refused
    // access for (ADR-0096, ADR-0098): another process has locked part of the file, the process lacks permission, or the
    // storage failed; its Cause says which where the evidence shows it. It stands in for SQLITE_IOERR, and, on Windows,
    // for the SQLITE_CORRUPT or SQLITE_NOTADB a keyed store reports when a refused page fails its authentication
    // (FileAccessFailure reads the file itself only there). Null when nothing shows a refused access: the caller
    // rethrows SQLite's own error unchanged. The four call sites (ExecuteWrite, ExecuteRead and the two
    // append paths) catch outside the write gate and after the read connection is disposed, so the file check never
    // holds either.
    private StoreFileAccessException? RefusedAccess(SqliteException ex) => FileAccessFailure.ForOperation(ex, DataSource);

    // SQLITE_BUSY (5) / SQLITE_LOCKED (6) as the extended code — a terminal held-lock timeout: the lock stayed
    // held past the busy_timeout budget AND Microsoft.Data.Sqlite's command-timeout retry. The extended code is
    // matched deliberately so BUSY_SNAPSHOT (extended 517 — a stale read-snapshot conflict, NOT a held-lock
    // timeout, with the same primary code 5) and LOCKED_SHAREDCACHE are NOT swept in; they propagate unchanged.
    private static bool IsLockContention(SqliteException ex) =>
        ex.SqliteExtendedErrorCode is SqliteResultCodes.Busy or SqliteResultCodes.Locked;

    // Build the typed, actionable StoreBusyException for terminal lock contention (ADR-0062), instead of leaking
    // SQLite's raw "database is locked" message (the elegant-error contract). A dedicated type — distinct from a
    // corrupt-database error (which never reaches here: IsLockContention matches only the busy/locked extended
    // codes) — so a consumer can catch "retry me" precisely. It derives from TimeoutException. Its four call sites
    // (the single-event and batch append paths, ExecuteWrite and ExecuteRead) each use an inline catch, so the hot
    // path allocates no closure.
    private static StoreBusyException ContentionTimeout(SqliteException inner) => new(
        "The Metatron SQLite database is under sustained lock contention: another writer (often another process) "
        + "held the write lock past the busy-timeout budget (SqliteDatabaseOptions.BusyTimeoutMs). Retry the "
        + "operation, or raise BusyTimeoutMs if prolonged contention is expected.", inner);

    // Runs work on a read connection: per-operation from the factory (a pool hit when pooling is on; WAL
    // readers don't block the writer), except when reads must serialize on the gated writer connection — for
    // in-memory databases (a fresh connection would be a different empty database) and for Exclusive locking
    // (the writer holds the database lock, so a second connection cannot open — ADR-0028).
    internal T ExecuteRead<T>(Func<SqliteConnection, T> work)
    {
        if (_serializeReads)
            return ExecuteOnWriterConnection(work, refuseOnceClosing: false); // guarded inside it

        try
        {
            // Register, then check. Incrementing before reading _disposed is the handshake with Dispose, which sets
            // _disposed and then waits for this count to drain: either this read sees _disposed and never opens a
            // connection, or Dispose sees the registration and waits for the read to finish before zeroing keys.
            Interlocked.Increment(ref _activeReads);
            try
            {
                // Guard before opening a fresh pooled connection: after Dispose cleared the pool, a new connection
                // would open the database with no migrations applied and leak the misleading "no such table: events".
                ObjectDisposedException.ThrowIf(_disposed, this);
                using var connection = _factory.Open();
                try
                {
                    return work(connection);
                }
                catch (SqliteException ex) when (IsLockContention(ex))
                {
                    throw ContentionTimeout(ex);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _activeReads);
            }
        }
        catch (SqliteException ex) when (FileAccessFailure.MayBeRefusedAccess(ex))
        {
            // After the connection is disposed and the read deregistered, so a Dispose never waits on this file check.
            if (RefusedAccess(ex) is { } refused)
                throw refused;
            throw;
        }
        catch (StoreOpenException ex) when (ex is { Failure: StoreOpenFailure.CannotOpen, InnerException: SqliteException inner }
                                             && FileAccessFailure.MayBeRefusedAccess(inner))
        {
            // The read's own connection could not open because the file refused a read of page 1 (Open has already
            // named the cause). To the caller this is a failed read of an open store, so it gets the read's error type,
            // with the cause the open found.
            throw new StoreFileAccessException(ex.FileAccessCause, ex.Message, inner);
        }
    }

    // Waits until no off-gate read is running (see _activeReads). Called by Dispose/DisposeAsync after _disposed is
    // set, so no new read can start, and before ClearPool and ZeroKeyMaterial. Every read is finite internal work: the
    // streaming APIs materialize each page inside one read and never yield to the caller while holding it, and the
    // integrity walk checks _disposed on every row, so a long walk abandons promptly with ObjectDisposedException.
    // Spinning escalates to yielding and short sleeps, so a longer read costs no busy CPU.
    private void WaitForInFlightReads() => SpinWait.SpinUntil(() => Volatile.Read(ref _activeReads) == 0);

    // Runs a multi-statement read against a single pinned WAL snapshot (ADR-0046). A plain ExecuteRead
    // leaves the connection in autocommit, so in WAL mode every statement the work issues acquires its OWN read
    // snapshot — a concurrent append committing mid-work becomes partially visible (e.g. the row scan stops at
    // head N but a follow-up head/anchor read sees N+1), which a consistency check like VerifyIntegrity would
    // misread as tampering. `BEGIN DEFERRED` takes the snapshot on the first read and holds it for every later
    // read, so the whole sequence sees one consistent point-in-time. The transaction is read-only; it is rolled
    // back (never commits writes) and disposed before returning. On the serialized-reads path (in-memory/Exclusive)
    // the gated writer connection blocks concurrent appends anyway, but pinning a snapshot there is equally
    // correct and keeps the two paths behaviorally identical.
    internal T ExecuteReadInSnapshot<T>(Func<SqliteConnection, SqliteTransaction, T> work) => ExecuteRead(connection =>
    {
        // `DEFERRED` so the read snapshot is acquired lazily on the first `SELECT`, matching every other read path's
        // isolation; an `IMMEDIATE` here would needlessly take a write lock for a read-only walk. The transaction is
        // handed to the work because Microsoft.Data.Sqlite requires every command issued while a local transaction
        // is pending to carry that same transaction object (a command left at Transaction == null throws) — so the
        // work threads it onto each command/helper to enlist them all in the one pinned snapshot.
        using var snapshot = connection.BeginTransaction(deferred: true);
        var result = work(connection, snapshot);
        snapshot.Rollback(); // read-only: discard the (empty) transaction without implying any write intent
        return result;
    });
}
