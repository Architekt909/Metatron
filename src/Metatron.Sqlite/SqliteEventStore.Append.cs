using System.Globalization;
using System.Text;
using Metatron.Security;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

// The durable write port: the three Append overloads, their async twins (ADR-0073), and the one INSERT they share.
public sealed partial class SqliteEventStore
{
    // Round-trip ("O") format preserves the full instant + offset for DateTimeOffset. It is the text stored in
    // events.occurred_at and snapshots.created_at, and the chain hashes occurred_at as that text, so every instant this
    // adapter stores, hashes or compares (the re-key replay digest) is formatted and parsed through the two helpers
    // below, never by hand.
    private const string RoundtripFormat = "O";

    // An instant as the database stores it (ISO 8601 round-trip text, culture-invariant).
    internal static string FormatStoredInstant(DateTimeOffset instant) =>
        instant.ToString(RoundtripFormat, CultureInfo.InvariantCulture);

    // The exact inverse of FormatStoredInstant: RoundtripKind keeps the stored offset rather than converting to local.
    internal static DateTimeOffset ParseStoredInstant(string storedText) =>
        DateTimeOffset.Parse(storedText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    /// <inheritdoc/>
    public EventEnvelope Append(EventData data)
    {
        ThrowIfReadOnly();
        ArgumentNullException.ThrowIfNull(data);
        EventData.ValidateForAppend(data); // reject blank/whitespace StreamId or Kind up front
        RequirePayloadEncryptionForKeyScope(data);
        return AppendOne(data, expectedStreamVersion: null);
    }

    /// <inheritdoc/>
    public EventEnvelope Append(EventData data, long expectedStreamVersion)
    {
        ThrowIfReadOnly();
        ArgumentNullException.ThrowIfNull(data);
        EventData.ValidateForAppend(data); // reject blank/whitespace StreamId or Kind up front
        RequirePayloadEncryptionForKeyScope(data);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedStreamVersion);
        return AppendOne(data, expectedStreamVersion);
    }

    // The one single-event append behind both public overloads. A refused file access is named outside the write gate
    // (ADR-0096; see RefusedAccess), after AppendOneUnderGate has released it.
    private EventEnvelope AppendOne(EventData data, long? expectedStreamVersion)
    {
        try
        {
            return AppendOneUnderGate(data, expectedStreamVersion);
        }
        catch (SqliteException ex) when (FileAccessFailure.MayBeRefusedAccess(ex))
        {
            if (RefusedAccess(ex) is { } refused)
                throw refused;
            throw;
        }
    }

    // With an expectedStreamVersion this is the atomic verify-and-append of ADR-0013; without one it appends
    // unconditionally. The caller has validated the event.
    private EventEnvelope AppendOneUnderGate(EventData data, long? expectedStreamVersion)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Encode (possibly zstd-compress) outside the gate so concurrent appenders can compress in
        // parallel; only the actual write — and the id/time stamping, so id order matches sequence
        // order — is serialized.
        var (payload, codec) = EncodePayload(data.Payload);

        EventEnvelope envelope;
        lock (_writeGate)
        {
            // Re-check closing/disposed inside the gate (ADR-0043): the pre-gate _disposed check above can pass and
            // then this append can win the gate after Dispose set _closing and the replication pump already ran
            // its final flush. Committing here would be local-durable but never replicated. Failing closed keeps
            // the pump's final flush the true tail. _disposed covers a fully-disposed store (closed connection).
            ThrowIfClosingOrDisposed();

            var mintable = MintableScopes(data);
            var mintPending = false;
            try
            {
                // The row insert and the head-anchor upsert commit as ONE unit (ADR-0025): otherwise a crash
                // between an autocommit insert and the anchor write would leave the anchor lagging by one row,
                // and the next verify would falsely report a truncated tail. The transaction makes the anchor
                // exactly track the log, and makes the version check and the insert commit or fail together
                // (ADR-0013); disposing an uncommitted transaction rolls back, so a throw path leaves no trace.
                // `BEGIN IMMEDIATE` (deferred: false) — acquire the write lock before InsertEvent reads the committed
                // head, so the head-read + row-insert + chain_head `UPSERT` are one atomic unit against every other
                // writer, in-process AND cross-process. A `DEFERRED` begin takes the write lock only at the insert,
                // leaving a window where another process commits between the head read and the insert → a forked chain.
                using var transaction = _writeConnection.BeginTransaction(deferred: false);

                // Idempotency dedup (ADR-0066): with the write lock held by `BEGIN IMMEDIATE`, any prior commit
                // carrying this (stream, key) is visible AND no other writer can slip one in before this insert. A
                // hit means this is a retry into an ambiguous "did it commit?" failure — return the already-stored
                // event as a defined no-op: no new row, no sequence consumed, no notification (the original append
                // already signalled). Returning here disposes the transaction, rolling back the (empty) unit. It runs
                // before the version check: a retry of an append that already committed carries a now-stale expected
                // version (the original advanced the stream), so the check would raise a false ConcurrencyException.
                if (data.IdempotencyKey is { } idempotencyKey
                    && TryReadByIdempotencyKey(data.StreamId, idempotencyKey, transaction) is { } duplicate)
                    return duplicate;

                if (expectedStreamVersion is { } expected)
                {
                    var actual = ReadStreamVersion(_writeConnection, transaction, data.StreamId);
                    if (actual != expected)
                        throw new ConcurrencyException(data.StreamId, expected, actual);
                }

                // The predecessor must be the committed head read under the write lock — the chain is a single
                // global backward link, so a head remembered by this process goes stale the instant another process
                // commits, forking the chain. `BEGIN IMMEDIATE` makes this head read + the insert atomic against every
                // other writer (in- AND cross-process); SQLite serializes write transactions, so the next writer
                // reads this commit's head and links off it. NextSequence reads the `AUTOINCREMENT` high-water mark.
                // The configuration test and the head-anchor test run on that same head, after the duplicate return and
                // the version check; a damaged head hash is refused first, by the seed. The head-anchor test keeps the
                // UpsertChainHead below from re-anchoring on a head below the recorded one (a dropped tail).
                var sequence = NextSequence(transaction);
                var verdict = ReadChainVerdict(_writeConnection, transaction);
                var predecessor = AppendSeed(verdict.Head);
                verdict.ThrowIfRefused();

                // Encryption runs here, inside the gate and the transaction (ADR-0018): the first use of a scope
                // mints its data key and inserts its wrapped row in this transaction, so a refused or failed append
                // rolls the key row back with the event, and the finally below evicts the key from the cache.
                mintPending = true;
                (payload, codec) = EncryptIfConfigured(payload, codec, mintable[0], transaction);
                var inserted = InsertEvent(data, payload, codec, sequence, predecessor, transaction);
                UpsertChainHead(_writeConnection, transaction, inserted.Envelope.Sequence, inserted.ChainHash);
                transaction.Commit();
                mintPending = false;
                RememberVerifiedHead((inserted.Envelope.Sequence, inserted.ChainHash));
                envelope = inserted.Envelope;
            }
            catch (SqliteException ex) when (IsLockContention(ex))
            {
                // Terminal cross-process write-lock contention on the append hot path: translate the raw
                // "database is locked" leak into the typed, retryable StoreBusyException (elegant-error contract,
                // ADR-0062). A ConcurrencyException is not a SqliteException, so it is unaffected.
                throw ContentionTimeout(ex);
            }
            finally
            {
                // An append that encrypted and did not commit may have minted a key the rollback removed; evict it
                // under the write gate so no later append encrypts under a key the table does not hold.
                if (mintPending)
                    ForgetCachedDataKeys(mintable);
            }
        }

        // Only a committed append notifies, and after the gate so dispatch can never extend the writer's critical
        // section (ADR-0015); the shipped EventNotifier treats heads as a monotonic watermark, so post-gate
        // reordering is harmless.
        _notifier?.NotifyAppended(envelope.Sequence);
        return envelope;
    }

    // The data-key scopes an append of `data` can mint: its own and, for a labelled pair, its stream's, which wraps the
    // pair's key (ADR-0103). The first entry is the event's own scope.
    private static PayloadKeyScope[] MintableScopes(EventData data)
    {
        var scope = new PayloadKeyScope(data.StreamId, data.KeyScope);
        return scope.IsLabelled ? [scope, scope.StreamScope] : [scope];
    }

    // A key-scope label is a promise that the event can be erased by destroying its pair's key, and only payload
    // encryption has such a key (ADR-0103). Refused before anything is written, so a store with no payload provider, even
    // one whose file is encrypted, never accepts an event whose erasure it could not deliver.
    private void RequirePayloadEncryptionForKeyScope(EventData data)
    {
        if (data.KeyScope is { } label && _payloadMasterKey is null)
            throw new InvalidOperationException(
                $"An event with key scope '{label}' cannot be appended: this store has no payload encryption, so there is no "
                + "data key to shred for it. Pass a payloadKeyProvider to SqliteEventStore (a file key such as Password or "
                + "RawKey encrypts the file, not each key scope), or append the event without a KeyScope.");
    }

    /// <inheritdoc/>
    public IReadOnlyList<EventEnvelope> Append(IReadOnlyList<EventData> batch)
    {
        // Before the empty-batch shortcut too, so a no-op never reports success on a read-only store (ADR-0101).
        ThrowIfReadOnly();

        // A refused file access is named outside the write gate (ADR-0096; see RefusedAccess).
        try
        {
            return AppendBatch(batch);
        }
        catch (SqliteException ex) when (FileAccessFailure.MayBeRefusedAccess(ex))
        {
            if (RefusedAccess(ex) is { } refused)
                throw refused;
            throw;
        }
    }

    // The batch append of ADR-0056: all or nothing, one transaction, contiguous sequences.
    private EventEnvelope[] AppendBatch(IReadOnlyList<EventData> batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Empty batch is a no-op: no transaction, no sequence consumed, no notification (ADR-0056).
        if (batch.Count == 0)
            return [];

        // Validate the whole batch up front so an invalid event rejects it with zero log side effects — before
        // any key minting or row insert (all-or-nothing, ADR-0056). A null element is a caller contract
        // violation, exactly like the single path's null guard.
        foreach (var data in batch)
        {
            if (data is null)
                throw new ArgumentNullException(nameof(batch), "The batch contains a null event.");
            EventData.ValidateForAppend(data); // reject blank/whitespace StreamId or Kind up front
            RequirePayloadEncryptionForKeyScope(data);
        }

        // Encode (possibly zstd-compress) every payload outside the gate so concurrent appenders still compress
        // in parallel; only the actual write is serialized — the same split as the single path.
        var encoded = new (object Payload, long Codec)[batch.Count];
        for (var i = 0; i < batch.Count; i++)
            encoded[i] = EncodePayload(batch[i].Payload);

        var envelopes = new EventEnvelope[batch.Count];
        lock (_writeGate)
        {
            // Re-check inside the gate (ADR-0043): a batch that won the gate after Dispose began closing (and the
            // replication pump final-flushed) must not commit past the flush — same fail-closed as the single path.
            ThrowIfClosingOrDisposed();

            var mintable = batch.SelectMany(MintableScopes).Distinct().ToArray();
            var mintPending = false;
            try
            {
                // ONE transaction / ONE fsync for the whole batch (ADR-0056). `BEGIN IMMEDIATE` takes the write lock
                // up front so the head read, every row insert, and the single head-anchor upsert are one atomic unit
                // against every other writer — in-process AND cross-process. Disposing the uncommitted transaction
                // rolls the whole batch back, so a mid-batch failure leaves no row (all-or-nothing).
                using var transaction = _writeConnection.BeginTransaction(deferred: false);

                // The batch chains as a contiguous run: read the committed head + the next sequence once under the
                // write lock, then link each event off the previous event's in-memory hash (predecessor[0] = the
                // committed head, predecessor[i] = the hash just computed for event i-1). `AUTOINCREMENT` assigns
                // firstSequence, firstSequence+1, … contiguously because we hold the write lock and the counter is
                // never reused; each insert's RETURNING confirms the predicted value (a divergence throws). This
                // reproduces, byte for byte, what N single Append calls would chain and sequence — proven by the
                // batch-equals-singles equivalence test.
                // The configuration and head-anchor tests run on that head before any insert, after the damaged-seed
                // refusal.
                var firstSequence = NextSequence(transaction);
                var verdict = ReadChainVerdict(_writeConnection, transaction);
                var predecessor = AppendSeed(verdict.Head);
                verdict.ThrowIfRefused();

                // Encryption, and the data-key mint it triggers on the first use of a scope (ADR-0018), runs inside
                // this transaction, as in the single path, so a refused or failed batch stores no key row.
                mintPending = true;
                for (var i = 0; i < batch.Count; i++)
                    encoded[i] = EncryptIfConfigured(encoded[i].Payload, encoded[i].Codec, new PayloadKeyScope(batch[i].StreamId, batch[i].KeyScope), transaction);

                for (var i = 0; i < batch.Count; i++)
                {
                    var inserted = InsertEvent(batch[i], encoded[i].Payload, encoded[i].Codec, firstSequence + i, predecessor, transaction);
                    envelopes[i] = inserted.Envelope;
                    predecessor = inserted.ChainHash; // the next event links off this one
                }

                // ONE head-anchor upsert for the batch's final event (ADR-0025), committed atomically with every
                // row — so the anchor tracks the log exactly and a crash mid-batch leaves neither rows nor a stale anchor.
                UpsertChainHead(_writeConnection, transaction, envelopes[^1].Sequence, predecessor);
                transaction.Commit();
                mintPending = false;
                RememberVerifiedHead((envelopes[^1].Sequence, predecessor));
            }
            catch (SqliteException ex) when (IsIdempotencyKeyConflict(ex))
            {
                // A batch carried an idempotency key already committed (or duplicated within the batch). Batch
                // append enforces per-stream uniqueness but does NOT dedup-skip (ADR-0066) — that would break the
                // all-or-nothing, contiguous-sequence contract — so the whole batch rolled back. Translate the raw
                // UNIQUE-constraint leak into an actionable message (the elegant-error contract).
                throw new InvalidOperationException(BatchIdempotencyConflictMessage, ex);
            }
            catch (SqliteException ex) when (IsLockContention(ex))
            {
                throw ContentionTimeout(ex);
            }
            finally
            {
                // As in the single path: evict any key the rolled-back transaction minted.
                if (mintPending)
                    ForgetCachedDataKeys(mintable);
            }
        }

        // One notification for the batch head after the gate (ADR-0015): the notifier treats heads as a monotonic
        // watermark, so signalling the final sequence once wakes catch-up to read the whole batch — no per-event fan-out.
        _notifier?.NotifyAppended(envelopes[^1].Sequence);
        return envelopes;
    }

    // ── Async durable append (ADR-0073) ──────────────────────────────────────────
    // The async twins of the three synchronous Append overloads above, implementing IAsyncEventWriter on the
    // per-operation store so an async host (an MCP server, a web handler, an agent runtime) can `await` a durable
    // append without the long-lived DurableChannelWriter. The intended shape (ADR-0073) is the multi-process-safe
    // one: open a fresh store under the consumer's cross-process lock → await AppendAsync → dispose, so every write
    // reads the real committed chain head from disk (a head cached by a long-lived process would fork the chain).
    //
    // Mechanism. SQLite has no async I/O: Microsoft.Data.Sqlite's *Async ADO.NET methods execute synchronously
    // (MS Learn, "Async limitations") — there is no genuine async write to await. Each twin therefore runs the
    // existing synchronous Append on a dedicated thread (TaskCreationOptions.LongRunning) and hands back its Task:
    // the blocking commit/fsync runs off the caller's thread-pool thread (no sync-over-async starvation), and
    // LongRunning dedicates a thread instead of borrowing a pool thread, so a burst of per-op appends cannot
    // exhaust the pool. That off-pool dedication is the distinction from Task.Run (which queues to the pool) —
    // genuine async, not Task.Run fakery (the same contract ADR-0058's DurableChannelWriter holds). Because each
    // twin runs the byte-for-byte same code path as its sync sibling — same `BEGIN IMMEDIATE` write lock, same fresh
    // ReadActualHead, same NextSequence, same chain hash — the assigned sequence and the written bytes are
    // identical, so replay determinism / the golden oracle are unaffected and per-op cross-process safety
    // (ADR-0032) is inherited unchanged.

    /// <inheritdoc/>
    public Task<EventEnvelope> AppendAsync(EventData data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        return RunDurableAppendAsync(() => Append(data), cancellationToken);
    }

    /// <inheritdoc/>
    public Task<EventEnvelope> AppendAsync(EventData data, long expectedStreamVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedStreamVersion);
        return RunDurableAppendAsync(() => Append(data, expectedStreamVersion), cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<EventEnvelope>> AppendAsync(IReadOnlyList<EventData> batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        return RunDurableAppendAsync(() => Append(batch), cancellationToken);
    }

    // Offload a synchronous durable Append to a dedicated (non-pool) thread and hand back its Task. The arg/range
    // guards run synchronously at the call site (DurableChannelWriter's house style) so a misuse faults eagerly;
    // everything the offloaded Append throws — ConcurrencyException, the typed StoreBusyException,
    // ObjectDisposedException, the batch idempotency-conflict — surfaces as the awaited Task's fault, unchanged.
    // Cancellation (ADR-0073, mirroring the IAsyncEventWriter contract): a token already cancelled when StartNew
    // runs yields a Canceled Task whose delegate never executes — so "cancel before the write" writes nothing —
    // but once the synchronous append has begun it runs to durable completion (a committed write cannot be
    // un-done). _disposed is checked up front to fault fast without spinning a thread; the offloaded Append
    // re-checks _closing/_disposed under the write gate (the ADR-0043 fail-closed), so a Dispose racing this call
    // still fails closed rather than committing past the replication pump's final flush.
    private Task<T> RunDurableAppendAsync<T>(Func<T> durableAppend, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.Factory.StartNew(
            durableAppend,
            cancellationToken,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default);
    }

    // Fail an append, or a write through ExecuteWrite, closed if the store is closing or closed (ADR-0043). Must be called
    // under the write gate: _closing and _disposed are both written under it, so a caller holding the gate sees a stable
    // value. _closing is set the instant a close begins (before the pump's final flush), so nothing it guards commits
    // after the flush; _disposed is set once the connection is closed. Both throw the typed ObjectDisposedException
    // naming this store, never a raw vendor "connection is closed" error.
    private void ThrowIfClosingOrDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ObjectDisposedException.ThrowIf(_closing, this);
    }

    // The hash the next append chains from: the committed head's stored hash (genesis for a pre-chain head), or genesis
    // on an empty log. A damaged head hash refuses the append rather than chaining new rows off tampered state.
    private static byte[] AppendSeed((long Sequence, byte[] ChainHash)? committedHead) =>
        committedHead is { } head
            ? RequireWellFormedSeed(head.Sequence, head.ChainHash)
            : ChainHash.Genesis;

    // The one INSERT all append paths share — the caller holds the write gate and supplies both the sequence
    // `AUTOINCREMENT` will assign and the chain predecessor (computed once at each call site via NextSequence +
    // AppendSeed; a batch threads the previous event's hash so the run chains contiguously). Stamps id/time
    // inside the gate so id order matches sequence order, computes the chain hash over the predecessor (ADR-0017),
    // binds the row, and reads the assigned sequence back from the `INSERT` itself: `RETURNING` produces a one-row
    // result (ExecuteScalar = first column of first row), which ties the read-back to this statement; the
    // connection-scoped last_insert_rowid() would be correct only under a single-writer assumption (ADR-0012).
    // `RETURNING` needs SQLite 3.35 or later; the SQLite3MultipleCiphers bundle this package pins
    // (SQLite3MC.PCLRaw.bundle, see Metatron.Sqlite.csproj) carries a far newer SQLite.
    private (EventEnvelope Envelope, byte[] ChainHash) InsertEvent(
        EventData data, object payload, long codec, long sequence, byte[] predecessor, SqliteTransaction? transaction)
    {
        var id = _ids.NewId();
        var occurredAt = _clock.UtcNow;
        var occurredAtText = FormatStoredInstant(occurredAt);

        var chainHash = ChainHash.Compute(_chainKey, predecessor, new ChainFrame
        {
            Id = id,
            Sequence = sequence,
            OccurredAtText = occurredAtText,
            StreamId = data.StreamId,
            Kind = data.Kind,
            PayloadCodec = codec,
            StoredPayload = payload as byte[] ?? Encoding.UTF8.GetBytes((string)payload),
            SchemaVersion = data.SchemaVersion,
            CorrelationId = data.CorrelationId,
            CausationId = data.CausationId,
            Metadata = data.Metadata,
        });

        using var cmd = _writeConnection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            """
            INSERT INTO events (id, occurred_at, stream_id, kind, payload, schema_version, payload_codec,
                                correlation_id, causation_id, metadata, chain_hash, idempotency_key)
            VALUES ($id, $occurred_at, $stream_id, $kind, $payload, $schema_version, $payload_codec,
                    $correlation_id, $causation_id, $metadata, $chain_hash, $idempotency_key)
            RETURNING sequence;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$occurred_at", occurredAtText);
        cmd.Parameters.AddWithValue("$stream_id", data.StreamId);
        cmd.Parameters.AddWithValue("$kind", data.Kind);
        cmd.Parameters.AddWithValue("$payload", payload);
        cmd.Parameters.AddWithValue("$schema_version", data.SchemaVersion);
        cmd.Parameters.AddWithValue("$payload_codec", codec);
        // Null consumer metadata binds as SQL NULL (AddWithValue refuses a raw null reference).
        cmd.Parameters.AddWithValue("$correlation_id", (object?)data.CorrelationId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$causation_id", (object?)data.CausationId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$metadata", (object?)data.Metadata ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$chain_hash", chainHash);
        // The idempotency key (ADR-0066) is stored but NOT chained (not in ChainFrame above): it is a write-path
        // dedup control, not domain content, and chaining it would break verification of pre-migration-#11 rows.
        // The per-stream partial unique index (ux_events_stream_idempotency) is its integrity guarantee. A NULL
        // key is unconstrained (the partial index skips NULLs), so keyless appends pay nothing.
        cmd.Parameters.AddWithValue("$idempotency_key", (object?)data.IdempotencyKey ?? DBNull.Value);

        var assigned = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (assigned != sequence)
            throw new InvalidOperationException(
                $"Sequence prediction diverged: chained as {sequence} but SQLite assigned {assigned}. The chain row is invalid; failing loudly.");

        var envelope = new EventEnvelope
        {
            Id = id,
            Sequence = sequence,
            OccurredAt = occurredAt,
            StreamId = data.StreamId,
            Kind = data.Kind,
            Payload = data.Payload,
            SchemaVersion = data.SchemaVersion,
            CorrelationId = data.CorrelationId,
            CausationId = data.CausationId,
            Metadata = data.Metadata,
        };
        return (envelope, chainHash);
    }

    // The existing event carrying (streamId, idempotencyKey), or null when none — the ADR-0066 dedup lookup.
    // Read inside the append's `BEGIN IMMEDIATE` transaction (the caller threads it in), so it observes the latest
    // committed state under the held write lock: a prior append with this key is visible here, and no concurrent
    // writer can commit another between this check and the caller's insert. Served by the partial
    // ux_events_stream_idempotency(stream_id, idempotency_key) index — a point lookup, at most one row (`UNIQUE`).
    // It selects EnvelopeColumns like every read, so the returned envelope decodes identically to any other read.
    private EventEnvelope? TryReadByIdempotencyKey(string streamId, string idempotencyKey, SqliteTransaction transaction)
    {
        using var cmd = _writeConnection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            $"""
            SELECT {EnvelopeColumns}
            FROM events
            WHERE stream_id = $stream AND idempotency_key = $key
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$stream", streamId);
        cmd.Parameters.AddWithValue("$key", idempotencyKey);
        return ReadSingleOrNull(cmd);
    }

    // The sequence `AUTOINCREMENT` will assign next: the high-water mark plus one. Runs under the write gate, so no
    // other append can interleave between this read and the INSERT.
    private long NextSequence(SqliteTransaction? transaction) =>
        ReadSequenceHighWater(_writeConnection, transaction) + 1;

    // The events table's `AUTOINCREMENT` high-water mark: the highest sequence the log ever assigned, which never falls,
    // even after a truncation deleted every event. The sqlite_sequence counter when present, else MAX(sequence), else 0.
    // The caller makes sure the events table exists.
    internal static long ReadSequenceHighWater(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        // sqlite_sequence holds `AUTOINCREMENT`'s high-water mark for the events table; it has no row
        // until the first insert, and MAX(sequence) covers that fresh-table case.
        cmd.CommandText =
            """
            SELECT COALESCE(
                (SELECT seq FROM sqlite_sequence WHERE name = 'events'),
                (SELECT COALESCE(MAX(sequence), 0) FROM events));
            """;
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // A `UNIQUE`-constraint violation on the idempotency-key index specifically (ADR-0066) — NOT the `id UNIQUE`
    // constraint (an id-generator collision is a genuine fault, never a dedup signal). The extended code narrows
    // to a `UNIQUE` violation; the column-name match selects the ux_events_stream_idempotency index from the
    // message SQLite composes ("UNIQUE constraint failed: events.stream_id, events.idempotency_key").
    private static bool IsIdempotencyKeyConflict(SqliteException ex) =>
        ex.SqliteExtendedErrorCode == SqliteResultCodes.ConstraintUnique
        && ex.Message.Contains("idempotency_key", StringComparison.Ordinal);

    // The actionable message for a batch idempotency-key collision (ADR-0066). The InMemoryEventLog double raises
    // the same shape so the contract test sees identical behavior across stores.
    private const string BatchIdempotencyConflictMessage =
        "A batch append carried an idempotency key that already exists, or duplicated one within the batch. Batch "
        + "append enforces per-stream idempotency-key uniqueness but does not dedup-skip (ADR-0066): the whole "
        + "batch rolled back. Use single-event Append for retryable idempotent writes, or ensure the batch's keys "
        + "are unused and unique.";
}
