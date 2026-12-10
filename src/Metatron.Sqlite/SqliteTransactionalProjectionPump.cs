using Metatron.Projections;

namespace Metatron.Sqlite;

/// <summary>
/// The exactly-once catch-up pump for a read model co-located in Metatron's SQLite database (Metatron
/// ADR-0065). Like <see cref="CatchUpPump"/> it pages forward from the stored checkpoint and folds each page,
/// but it commits the projection's read-model writes and the checkpoint advance in one SQLite transaction:
/// either every write in the page and the checkpoint land, or none do. A crash mid-page rolls back both, so the
/// next run re-reads from the durable checkpoint with no double-apply — genuine exactly-once processing, which
/// is only achievable when the read model and the checkpoint share one transactional store.
/// </summary>
/// <remarks>
/// This is the co-located case of ADR-0065. The other cases are handled by existing mechanisms, not this pump:
/// an external-store projection (the read model lives in another database/service) gets at-least-once delivery
/// made effectively-once by an idempotent apply keyed on the consumer idempotency key (ADR-0066); a
/// side-effecting projection (it sends email, calls an API) cannot get exactly-once at all — dedup at the sink.
/// <para>
/// Because apply and checkpoint are atomic, the checkpoint can never run ahead of the read model, so this pump
/// needs none of <see cref="CatchUpPump"/>'s resume-window reconciliation — the durable checkpoint alone is the
/// resume cursor. The apply callback must write only through the supplied <see cref="SqliteProjectionContext"/>
/// (the pump's transaction); a write on any other connection is not part of the atomic unit. If the callback
/// throws, the page's transaction rolls back, the checkpoint does not advance, and the exception propagates.
/// </para>
/// </remarks>
public sealed class SqliteTransactionalProjectionPump
{
    private readonly SqliteEventStore _store;
    private readonly SqliteCheckpointStore _checkpoints;
    private readonly int _pageSize;

    /// <summary>
    /// Creates a transactional pump over <paramref name="store"/>, advancing the co-located checkpoint store
    /// <paramref name="checkpoints"/>. <paramref name="pageSize"/> bounds both the events held in memory at once
    /// and the worst-case re-read window after a crash (a crash never costs more than the page in flight); the
    /// default is <see cref="CatchUpPump.DefaultPageSize"/>, the same as <see cref="CatchUpPump"/>.
    /// </summary>
    /// <exception cref="System.ArgumentNullException"><paramref name="store"/> or <paramref name="checkpoints"/> is null.</exception>
    /// <exception cref="System.ArgumentOutOfRangeException"><paramref name="pageSize"/> is zero or negative.</exception>
    public SqliteTransactionalProjectionPump(SqliteEventStore store, SqliteCheckpointStore checkpoints, int pageSize = CatchUpPump.DefaultPageSize)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(checkpoints);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);

        _store = store;
        _checkpoints = checkpoints;
        _pageSize = pageSize;
    }

    /// <summary>
    /// Pumps the read model named <paramref name="projectionName"/> from its stored checkpoint to the current
    /// head of the log, invoking <paramref name="apply"/> once per event with a transaction-bound
    /// <see cref="SqliteProjectionContext"/>, and committing each fully-applied page together with its checkpoint
    /// advance in one transaction. Returns the final checkpoint position. Catching up an already-current read
    /// model reads one empty page and writes nothing.
    /// </summary>
    /// <param name="projectionName">The checkpoint name for this read model.</param>
    /// <param name="apply">
    /// Folds one event into the co-located read model, writing only through the supplied
    /// <see cref="SqliteProjectionContext"/> so the write joins the page's atomic transaction.
    /// </param>
    /// <param name="cancellationToken">Cancels at page boundaries (a committed page stays committed).</param>
    /// <returns>The final checkpoint position (the head sequence reached).</returns>
    /// <exception cref="System.ArgumentException"><paramref name="projectionName"/> is null or empty.</exception>
    /// <exception cref="System.ArgumentNullException"><paramref name="apply"/> is null.</exception>
    /// <exception cref="StoreReadOnlyException">The store was opened read-only (ADR-0101).</exception>
    public long RunToHead(string projectionName, Action<EventEnvelope, SqliteProjectionContext> apply, CancellationToken cancellationToken = default)
    {
        // First, before a page is read: a read-only store never runs an apply callback or moves a checkpoint (ADR-0101).
        _store.ThrowIfReadOnly();
        ArgumentException.ThrowIfNullOrEmpty(projectionName);
        ArgumentNullException.ThrowIfNull(apply);

        var position = _checkpoints.GetPosition(projectionName);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Read one bounded page of committed events after the checkpoint (on a read connection). Events are
            // append-only and immutable, so reading them outside the write transaction is safe; only the apply +
            // checkpoint advance must be atomic, and that happens below under the writer gate.
            var page = _store.ReadFrom(position, _pageSize);
            if (page.Count == 0)
                return position;

            // Apply the whole page and advance the checkpoint to its last sequence in one transaction on the
            // writer connection (ADR-0065). BEGIN IMMEDIATE takes the write lock up front, like every other write
            // path; disposing the uncommitted transaction on any throw rolls back every read-model write and the
            // checkpoint together — the crash-consistency guarantee that makes processing exactly-once.
            position = _store.ExecuteProjectionWrite(connection =>
            {
                using var transaction = connection.BeginTransaction(deferred: false);
                var context = new SqliteProjectionContext(connection, transaction);

                var last = position;
                foreach (var @event in page)
                {
                    apply(@event, context);
                    last = @event.Sequence;
                }

                SqliteCheckpointStore.SetPositionInTransaction(connection, transaction, projectionName, last);
                transaction.Commit();
                return last;
            });
        }
    }
}
