using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Metatron.Testing;

/// <summary>
/// An in-memory, append-only <see cref="IEventWriter"/> + <see cref="IEventLog"/> with the same monotonic,
/// 1-based sequence semantics as the SQLite store — so a consumer can stand up a working event-sourced store
/// from Metatron's ports alone, and tests can run with no database. Thread-safe. When a
/// <paramref name="notifier"/> is supplied, it is signalled after every successful append (ADR-0015),
/// mirroring the SQLite store.
/// </summary>
public sealed class InMemoryEventLog(IClock clock, IIdGenerator ids, IEventNotifier? notifier = null) : IEventWriter, IAsyncEventWriter, IEventLog, IAsyncEventLog
{
    private readonly Lock _gate = new();
    private readonly List<EventEnvelope> _events = [];

    // Per-(stream, idempotency-key) lookup for ADR-0066 dedup. Only keyed appends populate it; a hit returns the
    // already-stored event instead of writing a duplicate, mirroring SqliteEventStore's per-stream unique index.
    private readonly Dictionary<(string Stream, string Key), EventEnvelope> _idempotency = [];
    private readonly IClock _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    private readonly IIdGenerator _ids = ids ?? throw new ArgumentNullException(nameof(ids));

    /// <inheritdoc/>
    public long LastSequence
    {
        get
        {
            lock (_gate)
                return _events.Count;
        }
    }

    /// <inheritdoc/>
    public EventEnvelope Append(EventData data)
    {
        EventData.ValidateForAppend(data); // null or blank StreamId/Kind rejected exactly as SqliteEventStore does
        EventEnvelope envelope;
        lock (_gate)
        {
            // Idempotency dedup (ADR-0066): a prior append with this (stream, key) returns as a defined no-op —
            // no new row, no notification (the original already signalled), mirroring SqliteEventStore.
            if (data.IdempotencyKey is { } key && _idempotency.TryGetValue((data.StreamId, key), out var existing))
                return existing;
            envelope = AppendLocked(data);
        }

        // Notify after the gate, mirroring the SQLite store (ADR-0015).
        notifier?.NotifyAppended(envelope.Sequence);
        return envelope;
    }

    /// <inheritdoc/>
    public EventEnvelope Append(EventData data, long expectedStreamVersion)
    {
        EventData.ValidateForAppend(data); // null or blank StreamId/Kind rejected exactly as SqliteEventStore does
        ArgumentOutOfRangeException.ThrowIfNegative(expectedStreamVersion);
        EventEnvelope envelope;
        lock (_gate)
        {
            // Idempotency dedup runs before the version check (ADR-0066), exactly like SqliteEventStore: a retry of
            // a committed append carries a stale expected version, so honoring the key first avoids a false conflict.
            if (data.IdempotencyKey is { } key && _idempotency.TryGetValue((data.StreamId, key), out var existing))
                return existing;
            // Identical semantics to SqliteEventStore (ADR-0013): the check and the append are one atomic
            // unit under the gate; a mismatch changes nothing.
            var actual = StreamVersionLocked(data.StreamId);
            if (actual != expectedStreamVersion)
                throw new ConcurrencyException(data.StreamId, expectedStreamVersion, actual);
            envelope = AppendLocked(data);
        }

        notifier?.NotifyAppended(envelope.Sequence);
        return envelope;
    }

    /// <inheritdoc/>
    public IReadOnlyList<EventEnvelope> Append(IReadOnlyList<EventData> batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.Count == 0)
            return [];

        // Validate the whole batch first — all-or-nothing, identical to SqliteEventStore (ADR-0056): an invalid
        // event rejects the batch before any append, and the single gate makes the run atomic and contiguous.
        foreach (var data in batch)
        {
            if (data is null)
                throw new ArgumentNullException(nameof(batch), "The batch contains a null event.");
            EventData.ValidateForAppend(data); // blank StreamId/Kind rejected exactly as SqliteEventStore does
        }

        var envelopes = new EventEnvelope[batch.Count];
        lock (_gate)
        {
            // Enforce per-stream idempotency-key uniqueness for the whole batch up front (ADR-0066): batch does not
            // dedup-skip, so a key already committed or duplicated within the batch fails it all-or-nothing,
            // mirroring SqliteEventStore's unique-index rejection — checked before any append so nothing lands.
            var seenInBatch = new HashSet<(string Stream, string Key)>();
            foreach (var data in batch)
                if (data.IdempotencyKey is { } key && (_idempotency.ContainsKey((data.StreamId, key)) || !seenInBatch.Add((data.StreamId, key))))
                    throw new InvalidOperationException(
                        "A batch append carried an idempotency key that already exists, or duplicated one within the batch. Batch "
                        + "append enforces per-stream idempotency-key uniqueness but does not dedup-skip (ADR-0066): the whole "
                        + "batch rolled back. Use single-event Append for retryable idempotent writes, or ensure the batch's keys "
                        + "are unused and unique.");

            for (var i = 0; i < batch.Count; i++)
                envelopes[i] = AppendLocked(batch[i]);
        }

        // One head notification after the gate, mirroring SqliteEventStore's single-notify-per-batch (ADR-0015).
        notifier?.NotifyAppended(envelopes[^1].Sequence);
        return envelopes;
    }

    // ── Async durable append (ADR-0073) ──────────────────────────────────────────
    // An in-memory append does no I/O, so each async twin runs the synchronous Append and returns an already
    // completed task; a token already cancelled writes nothing and yields a cancelled task.

    /// <inheritdoc/>
    public Task<EventEnvelope> AppendAsync(EventData data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        return RunAppend(() => Append(data), cancellationToken);
    }

    /// <inheritdoc/>
    public Task<EventEnvelope> AppendAsync(EventData data, long expectedStreamVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedStreamVersion);
        return RunAppend(() => Append(data, expectedStreamVersion), cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<EventEnvelope>> AppendAsync(IReadOnlyList<EventData> batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        return RunAppend(() => Append(batch), cancellationToken);
    }

    // The argument guards run eagerly at each call site, as SqliteEventStore's do. Every failure of the append
    // itself (ConcurrencyException, the ArgumentException for a blank field, the batch idempotency conflict)
    // faults the returned task, as the IAsyncEventWriter contract and SqliteEventStore both do — never a
    // synchronous throw, so code that starts several appends and then awaits them all behaves as it does
    // against the real store.
    [SuppressMessage("Design", "CA1031",
        Justification = "Not swallowed: every append failure is carried to the caller as the returned task's fault, the IAsyncEventWriter contract.")]
    private static Task<T> RunAppend<T>(Func<T> append, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<T>(cancellationToken);

        try
        {
            return Task.FromResult(append());
        }
        catch (Exception ex)
        {
            return Task.FromException<T>(ex);
        }
    }

    /// <inheritdoc/>
    public long StreamVersion(string streamId)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        lock (_gate)
            return StreamVersionLocked(streamId);
    }

    // Both members below run under _gate (callers hold it).
    private EventEnvelope AppendLocked(EventData data)
    {
        var envelope = new EventEnvelope
        {
            Id = _ids.NewId(),
            Sequence = _events.Count + 1,
            OccurredAt = _clock.UtcNow,
            StreamId = data.StreamId,
            Kind = data.Kind,
            Payload = data.Payload,
            SchemaVersion = data.SchemaVersion,
            CorrelationId = data.CorrelationId,
            CausationId = data.CausationId,
            Metadata = data.Metadata,
        };
        _events.Add(envelope);
        // Register a keyed append for ADR-0066 dedup (the key is not echoed on the envelope, only tracked here).
        if (data.IdempotencyKey is { } key)
            _idempotency[(data.StreamId, key)] = envelope;
        return envelope;
    }

    // Stream version = the (global) sequence of the stream's last event, or 0 when it has none (ADR-0013, as amended
    // by ADR-0033). _events is in ascending sequence order, so the last match is the stream's head; we scan from the
    // tail and stop at the first hit.
    private long StreamVersionLocked(string streamId)
    {
        for (var i = _events.Count - 1; i >= 0; i--)
            if (string.Equals(_events[i].StreamId, streamId, StringComparison.Ordinal))
                return _events[i].Sequence;
        return 0;
    }

    /// <inheritdoc/>
    public IReadOnlyList<EventEnvelope> ReadFrom(long afterSequence = 0)
    {
        lock (_gate)
            return [.. AfterLocked(afterSequence)];
    }

    /// <inheritdoc/>
    public IReadOnlyList<EventEnvelope> ReadFrom(long afterSequence, int limit)
    {
        // Parity with SqliteEventStore: a bounded forward page, limit <= 0 → empty (ADR-0005).
        if (limit <= 0)
            return [];
        lock (_gate)
            return [.. AfterLocked(afterSequence).Take(limit)];
    }

    /// <inheritdoc/>
    public IReadOnlyList<EventEnvelope> ReadStream(string streamId, long afterSequence = 0)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        lock (_gate)
            return [.. InStreamLocked(streamId, afterSequence)];
    }

    /// <inheritdoc/>
    public IReadOnlyList<EventEnvelope> ReadLatest(int count)
    {
        // Parity with SqliteEventStore: the newest `count` events, returned ascending (ADR-0005). `_events` is
        // already in ascending sequence order, so the last `count` entries are the newest tail and stay
        // ascending — no reverse needed. Skip clamps to 0 when count >= total, giving min(count, total).
        if (count <= 0)
            return [];
        lock (_gate)
            return [.. _events.Skip(Math.Max(0, _events.Count - count))];
    }

    /// <inheritdoc/>
    public IReadOnlyList<EventEnvelope> ReadStreamLatest(string streamId, int count)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        // Parity with SqliteEventStore (ADR-0077): the newest `count` events of one stream, returned ascending.
        // `_events` is in ascending sequence order, so the stream's matches preserve that order; TakeLast keeps
        // the last min(count, matches) of them — already ascending, no reverse needed. count <= 0 → empty.
        if (count <= 0)
            return [];
        lock (_gate)
            return [.. InStreamLocked(streamId, afterSequence: 0).TakeLast(count)];
    }

    /// <inheritdoc/>
    public IReadOnlyList<EventEnvelope> ReadByCorrelation(string correlationId)
    {
        ArgumentNullException.ThrowIfNull(correlationId);
        // Parity with SqliteEventStore (ADR-0057): all events of one correlation, ascending.
        lock (_gate)
            return [.. InCorrelationLocked(correlationId)];
    }

    /// <inheritdoc/>
    public EventEnvelope? ReadById(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        // Parity with SqliteEventStore (ADR-0057): the single event with this opaque id, or null. Ids are unique,
        // so the first match is the only match.
        lock (_gate)
            return _events.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal));
    }

    /// <inheritdoc/>
    public EventEnvelope? ReadBySequence(long sequence)
    {
        // Parity with SqliteEventStore (ADR-0077): the single event at this position, or null. This double is
        // strictly append-only with no truncation path, so `_events` holds sequences 1..Count contiguously and
        // the event with sequence S sits at _events[S-1]. Sequences are 1-based; anything outside [1, Count]
        // never existed → null. O(1), no scan.
        if (sequence <= 0)
            return null;
        lock (_gate)
            return sequence <= _events.Count ? _events[(int)(sequence - 1)] : null;
    }

    /// <inheritdoc/>
    public IAsyncEnumerable<EventEnvelope> ReadFromAsync(long afterSequence = 0, CancellationToken cancellationToken = default)
    {
        // Snapshot under the gate at call time for a consistent set (parity with the SQLite store's "as of the
        // call" reads), then stream it. In-memory has no real async I/O, so this is async by shape only.
        EventEnvelope[] snapshot;
        lock (_gate)
            snapshot = [.. AfterLocked(afterSequence)];
        return AsAsyncEnumerable(snapshot, cancellationToken);
    }

    /// <inheritdoc/>
    public IAsyncEnumerable<EventEnvelope> ReadStreamAsync(string streamId, long afterSequence = 0, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId); // eager (not deferred to enumeration), matching the sync ReadStream
        EventEnvelope[] snapshot;
        lock (_gate)
            snapshot = [.. InStreamLocked(streamId, afterSequence)];
        return AsAsyncEnumerable(snapshot, cancellationToken);
    }

    /// <inheritdoc/>
    public IAsyncEnumerable<EventEnvelope> ReadByCorrelationAsync(string correlationId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(correlationId); // eager, matching the sync ReadByCorrelation
        EventEnvelope[] snapshot;
        lock (_gate)
            snapshot = [.. InCorrelationLocked(correlationId)];
        return AsAsyncEnumerable(snapshot, cancellationToken);
    }

    // The read filters, each written once and shared by a synchronous read and its async twin. Callers hold _gate
    // and materialize the result before releasing it; `_events` is in ascending sequence order, and each filter
    // preserves that order.
    private IEnumerable<EventEnvelope> AfterLocked(long afterSequence) =>
        _events.Where(e => e.Sequence > afterSequence);

    private IEnumerable<EventEnvelope> InStreamLocked(string streamId, long afterSequence) =>
        _events.Where(e => string.Equals(e.StreamId, streamId, StringComparison.Ordinal) && e.Sequence > afterSequence);

    // A null correlation id never matches (ordinal comparison against a non-null id).
    private IEnumerable<EventEnvelope> InCorrelationLocked(string correlationId) =>
        _events.Where(e => string.Equals(e.CorrelationId, correlationId, StringComparison.Ordinal));

    // Yields a pre-captured snapshot as an async stream, honoring cancellation per item. The await marks the
    // method genuinely asynchronous (no fake Task.Run) without forcing a thread hop — in-memory reads do no async work.
    private static async IAsyncEnumerable<EventEnvelope> AsAsyncEnumerable(EventEnvelope[] snapshot, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        foreach (var @event in snapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return @event;
        }
    }
}
