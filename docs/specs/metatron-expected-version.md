# Spec - Metatron expected-version (optimistic concurrency) append

> The optimistic-concurrency write surface. The *why* lives in
> [ADR-0013](../adr/0013-expected-version-append.md); this is the *what* and *how*. The write and read ports are in
> [metatron-event-log.md](./metatron-event-log.md); how the store handles concurrency is in
> [metatron-thread-safe-store.md](./metatron-thread-safe-store.md).

## Model

**A stream's version is the larger of the global `Sequence` of its last event and its floor**, the sequence a
truncation recorded when it removed the stream's last event (see [Truncation](#truncation)); it is 0 when the stream
has neither (ADR-0013, as amended by [ADR-0033](../adr/0033-stream-version-is-the-head-sequence.md) for the last
event's sequence and by [ADR-0120](../adr/0120-retention-keeps-each-stream-version.md) for the floor). So the version
check passes `expectedStreamVersion: 0` only for a stream with no event and no floor: the natural value doubles as the
sentinel, with no magic constant. The idempotency dedup ([ADR-0066](../adr/0066-consumer-idempotency-key.md)) runs
before the check: when the stream already holds an event with the append's idempotency key, the append writes nothing
and returns that event with no version check.

The version is a **position, not a count**. It is not dense per stream, because other streams' appends interleave in
the global sequence. Get the next expected value from the appended envelope's `Sequence` or from `StreamVersion`, an
emptied stream included; do not assume `previous + 1`. A negative expected version is rejected with
`ArgumentOutOfRangeException` before any I/O.

## Surface

| Member | Contract |
| --- | --- |
| `IEventWriter.Append(EventData data, long expectedStreamVersion)` | Checks and appends as one atomic step: it appends **only** if the stream is still at the expected version. When the stream already holds an event with the call's idempotency key, it writes nothing and returns that event's envelope, before the version check (ADR-0066). Otherwise, on a version mismatch, it throws `ConcurrencyException` and changes **nothing**. It is opt-in per call: the plain `Append(EventData)` keeps last-write-wins, and its hot path is untouched. |
| `ConcurrencyException` (`Metatron`, derives from `InvalidOperationException`) | Carries `StreamId`, `ExpectedStreamVersion` and `ActualStreamVersion`. Retrying on a conflict is deliberately the consumer's job: Metatron has no aggregate base class, no retry policy and no command pipeline. |
| `IEventLog.StreamVersion(string streamId)` | The cheap read behind the pattern: the larger of the sequence of the stream's last event and its floor, or 0 when it has neither. The SQLite store reads both in one statement: `MAX(sequence)` over the stream's `ix_events_stream` range, from the index alone, and the stream's `stream_floors` row by its primary key. |

Implementations:

- `SqliteEventStore` makes it atomic with one **immediate transaction** (`BEGIN IMMEDIATE`): the write lock is taken
  up front, so the check and the insert commit or fail as a unit, even against a writer in another process. The
  store's in-process write lock already serializes its own appends. Disposing an uncommitted transaction rolls it
  back, so the throw path leaves no trace.
- `InMemoryEventLog` has the same semantics, under its lock.
- `SynchronizedEventWriter` forwards the call under its lock.
- `ChannelEventSink` deliberately has **no** expected-version append. The sink never throws, so it cannot host a
  check whose job is to throw; expected-version is a *writer* feature (ADR-0013).

## Truncation

`TruncateBelow` (ADR-0007) physically removes prefix rows. A stream that keeps a row keeps its head sequence as its
version (ADR-0033). For a stream whose every row lies below the kept sequence, `SqliteEventStore` first writes the
sequence of its last event as the stream's floor, in the same transaction as the delete, and never lowers a floor it
holds; the stream's version is then that sequence (ADR-0120). The consumer keeps no bookkeeping: `StreamVersion` is the source of
the next expected value for an emptied stream too. A count would not work: `COUNT(*)` falls after a prune, which would
report false conflicts and accept a stale write whose old version happens to match the smaller count.

The floors live in one table, added by migration #14:

```sql
CREATE TABLE stream_floors (
    stream_id     TEXT    NOT NULL PRIMARY KEY,
    head_sequence INTEGER NOT NULL CHECK (head_sequence > 0)
);
```

What the floors do not cover:

- A build without migration #14 neither writes nor reads floors. One that predates the newer-schema refusal of
  ADR-0119 opens a migrated file writable and truncates it without a floor. A store of an older build that opened the
  file before the migration truncates without a floor while it stays open.
- A stream emptied before migration #14 has no floor: the migration writes no row, so that stream reads 0.
- A floor row stays for good, after `Reclaim` too, and holds the stream id in plaintext like the other envelope data.
- Floor rows are outside the hash chain: `VerifyIntegrity` and `VerifyHead` do not check them.

## Invariant (property-tested)

With one stream at version k, N concurrent appends that all expect k give **exactly one success** and N−1
`ConcurrencyException`s, for any k and N (`ExpectedVersionAppendTests`: an in-memory property test and a SQLite
test with real threads). `ExpectedVersionAppendTests` also checks a stream whose prefix is pruned: its version stays
at the retained head, so a stale, lower expectation is still rejected (ADR-0033). `RetentionStreamVersionTests` checks
a stream that a truncation empties: its version stays the sequence of its last event, and an append expecting 0 is
refused (ADR-0120).

## Measurements

Measured on the maintainer's machine, with the same harness as the numbers in
[metatron-thread-safe-store.md](./metatron-thread-safe-store.md):

- A plain append: **1172.3 µs**, the same as before the feature (1025–1152 µs across runs on that machine). The plain
  path runs the same statements, through the `InsertEvent` code both paths share.
- A guarded round trip (a `StreamVersion` read plus an expected-version append): **1787.5 µs**. That is the opt-in
  cost of the version read and the transactional check-and-insert, measured when the check was a `COUNT(*)`. A
  consumer pays it only on the calls that ask for the guarantee.
