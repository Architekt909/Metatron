namespace Metatron;

/// <summary>
/// The synchronous, durable write port of the log: appends one event, assigning a globally monotonic
/// <see cref="EventEnvelope.Sequence"/>, and returns the stamped envelope. This is the system-of-record
/// write — it blocks until durable and may throw on a real failure. The non-blocking, never-throws
/// hot-path capture sink (<see cref="IEventSink"/>) drains into an <see cref="IEventWriter"/> behind the
/// scenes (ADR-0002 sink discipline). Metatron ADR-0001.
/// </summary>
public interface IEventWriter
{
    /// <summary>Durably appends <paramref name="data"/> and returns the stamped, sequenced envelope.</summary>
    /// <remarks>
    /// When <see cref="EventData.IdempotencyKey"/> is set and an event with the same (stream, key) is already
    /// stored, this is a defined no-op (Metatron ADR-0066): nothing is written and the already-stored event's
    /// envelope is returned, so a retry of an append that did commit stays write-once.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="data"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="data"/> fails <see cref="EventData.ValidateForAppend"/>:
    /// for example, its <see cref="EventData.StreamId"/> or <see cref="EventData.Kind"/> is empty or
    /// whitespace-only, or its <see cref="EventData.StreamId"/> fails
    /// <see cref="EventData.ValidateStreamId"/>.</exception>
    EventEnvelope Append(EventData data);

    /// <summary>
    /// Optimistic-concurrency append (Metatron ADR-0013): durably appends <paramref name="data"/> only if
    /// its stream is still at <paramref name="expectedStreamVersion"/>. The stream version is the larger of the global
    /// <see cref="EventEnvelope.Sequence"/> of the stream's last event and the floor a truncation recorded for it (see
    /// <see cref="IEventLog.StreamVersion"/>); the version check passes expected version <c>0</c> only for a stream with
    /// no event and no recorded floor. The check runs after the idempotency dedup (Metatron ADR-0066): when
    /// <see cref="EventData.IdempotencyKey"/> is set and the stream already holds an event with that key, nothing is
    /// written and that event's envelope is returned with no version check. A negative
    /// <paramref name="expectedStreamVersion"/> throws <see cref="ArgumentOutOfRangeException"/> before both. Reading
    /// the version back from a
    /// freshly-appended envelope's <see cref="EventEnvelope.Sequence"/>, or from
    /// <see cref="IEventLog.StreamVersion"/>, is the supported way to obtain the next expected value — do not
    /// assume it counts up by one per stream (other streams' appends interleave the global sequence, and a
    /// prefix truncation leaves the surviving head's version unchanged rather than renumbering it; ADR-0033).
    /// The check and the append are atomic. Plain <see cref="Append(EventData)"/> keeps last-write-wins
    /// semantics; expected-version is opt-in per call.
    /// </summary>
    /// <exception cref="ConcurrencyException">The stream's actual version differs from
    /// <paramref name="expectedStreamVersion"/> — reload fresh state and retry (retry policy is the
    /// caller's).</exception>
    EventEnvelope Append(EventData data, long expectedStreamVersion);

    /// <summary>
    /// Durably appends every event in <paramref name="batch"/> as ONE atomic unit (Metatron ADR-0056) and
    /// returns the stamped, sequenced envelopes in the same order. The batch commits under a single
    /// transaction / chain-walk / head-anchor update / fsync, so a high-rate producer (a game loop, a
    /// multi-event agent turn) is not capped at the disk's per-event fsync rate. Sequencing within the
    /// batch is <b>contiguous</b> and assigned by the single writer, so replay determinism is identical to
    /// appending the same events one by one. The append is <b>all-or-nothing</b>: if any event fails (e.g. a
    /// crypto-shredded stream), the whole batch rolls back and the log is unchanged. An empty batch is a no-op
    /// and returns an empty list. This overload keeps last-write-wins semantics (no expected-version variant).
    /// </summary>
    /// <exception cref="System.ArgumentNullException"><paramref name="batch"/> — or any element — is null.</exception>
    IReadOnlyList<EventEnvelope> Append(IReadOnlyList<EventData> batch);
}
