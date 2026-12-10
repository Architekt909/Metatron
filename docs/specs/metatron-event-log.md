# Spec - Metatron event log (ports and reads)

> The append-only event log: the write and read ports, the stored envelope, and the two shipped implementations. The
> *why* lives in the ADRs; this is the *what* and *how*. The decisions:
> [ADR-0001](../adr/0001-metatron-scope.md) (scope), [ADR-0002](../adr/0002-flight-recorder.md) (trace and oracle),
> [ADR-0005](../adr/0005-stream-reads.md) (stream and bounded reads),
> [ADR-0006](../adr/0006-synchronized-event-writer.md) (synchronized writer),
> [ADR-0007](../adr/0007-substrate-lifecycle.md) (compression, compaction, snapshots, archive, stats, reclaim; see
> [metatron-substrate-lifecycle.md](./metatron-substrate-lifecycle.md)),
> [ADR-0056](../adr/0056-batch-append.md) (batch append),
> [ADR-0057](../adr/0057-correlation-causation-read-ports.md) (correlation and causation reads, and their index),
> [ADR-0058](../adr/0058-async-writer-and-read-surface.md) (async durable writer and async streaming reads),
> [ADR-0060](../adr/0060-bounded-internal-read-paging.md) (bounded internal read paging),
> [ADR-0066](../adr/0066-consumer-idempotency-key.md) (consumer idempotency key), and
> [ADR-0077](../adr/0077-bounded-stream-tail-and-by-sequence-reads.md) (bounded stream tail read and by-sequence
> lookup). This spec links to them and does not restate them.

## Model

The log is the **source of truth**: an append-only sequence of immutable events. State is a **fold over events**.
Everything can be **replayed**, and **replay-to-sequence** rebuilds any projection's state at any past point. The log
has **no update or delete** path.

The store assigns every event a `Sequence` on append: global, monotonic and 1-based. `Kind` and `Payload` are
**opaque** to Metatron; the consumer owns their meaning (ADR-0001). Reads return events in ascending `Sequence` order
unless stated otherwise. Time enters a fold only through `IClock` or the event's `OccurredAt`, never the wall clock,
so replay stays deterministic.

## Types

| Type | Role |
| --- | --- |
| `EventData` | What the caller supplies for a new event: `StreamId`, `Kind`, `Payload`, `SchemaVersion`, plus the optional fields below. `StreamId` and `Kind` must be non-empty and not only whitespace, and `StreamId` must pass `EventData.ValidateStreamId`: it holds no U+0000 and no UTF-16 surrogate outside a well-formed pair. Every writer calls `EventData.ValidateForAppend(data)` at the append boundary, which otherwise throws an `ArgumentException` naming the field (`required` alone lets `""` and `"   "` through). `Payload` and `Metadata` are opaque and not validated. |
| `EventEnvelope` | The stored unit: `EventData`'s fields plus the `Id`, `OccurredAt` and `Sequence` the store stamps. An immutable `record`. |

**Causality metadata ([ADR-0011](../adr/0011-envelope-correlation-causation-metadata.md)).** Both records carry three
nullable, non-`required` fields, declared after `SchemaVersion`:

- `CorrelationId`: which originating request, run or session the event belongs to;
- `CausationId`: which earlier event directly triggered it;
- `Metadata`: opaque consumer JSON, under the same opacity rule as `Payload`.

Metatron assigns, validates and interprets none of them; the consumer supplies them or not. Code that built these
records before the fields existed compiles unchanged. The NDJSON trace **omits** them when null, so every older trace
line and committed golden stays byte-valid (an absent field reads as null).

**Key-scope label ([ADR-0103](../adr/0103-crypto-shred-a-key-scope-within-a-stream.md)).** `EventData.KeyScope` (`string?`) puts an
event under a data key of the pair (stream, label) so that pair can be destroyed alone; see
[metatron-crypto-shredding.md](./metatron-crypto-shredding.md). `null` is an ordinary event of the stream. It is validated at
the append boundary with `EventData.ValidateForAppend` and is not echoed on `EventEnvelope`.

**Idempotency key ([ADR-0066](../adr/0066-consumer-idempotency-key.md)).** `EventData` also carries an optional,
non-`required` `IdempotencyKey` (`string?`) that the consumer supplies. When set, it is **unique within the stream**:
a second single-event `Append` with the same `(StreamId, IdempotencyKey)` is a **defined no-op** that returns the
stored envelope instead of writing a duplicate. So retrying after an ambiguous "did it commit?" failure writes once.
When present, the key must not be blank (`ValidateForAppend` rejects whitespace, as for `Kind`); `null` (the default)
turns idempotency off for that append. The key controls duplicate writes and is separate from the tracing ids above:
it is **not echoed on `EventEnvelope`**, has **no read port**, and is **not part of the tamper-evident chain**. Its
integrity guarantee is the per-stream unique index, and leaving it out of the chain keeps rows written before it
existed verifiable. See the duplicate-write contract under `IEventWriter` below.

## Ports

### `IEventWriter`: the durable write port

| Member | Contract |
| --- | --- |
| `EventEnvelope Append(EventData data)` | Durably appends one event: assigns the next `Sequence`, stamps `Id` (from `IIdGenerator`) and `OccurredAt` (from `IClock`), and returns the stamped envelope. It blocks until the event is durable and may throw on a real failure. **Idempotency:** if `data.IdempotencyKey` is set and an event with that `(StreamId, key)` exists, this is a defined no-op that returns the **existing** envelope; no row is written and no `Sequence` is used. On the `expectedStreamVersion` overload the duplicate check runs **before** the version check, so a retry of an append that already committed returns the stored event instead of a false `ConcurrencyException`. |
| `IReadOnlyList<EventEnvelope> Append(IReadOnlyList<EventData> batch)` | Durably appends the whole batch as **one** transaction, chain walk, head-anchor update and fsync ([ADR-0056](../adr/0056-batch-append.md)), with **contiguous** sequences, and returns the stamped envelopes in order. It is **all-or-nothing**: any failure rolls back the whole batch and writes nothing. An empty batch returns an empty list. Last write wins (there is no expected-version variant). A producer that writes in bursts stops paying one fsync per event. **Idempotency keys are still unique** per stream, but a batch does **not** skip duplicates, because that would break the all-or-nothing, contiguous-sequence contract: a key already committed, or repeated within the batch, fails the whole batch with a clear `InvalidOperationException`. Use the single-event `Append` for retryable writes. |

The expected-version overload, `Append(EventData, long expectedStreamVersion)`, is in
[metatron-expected-version.md](./metatron-expected-version.md).

**Durability is set explicitly, not inherited.** The SQLite adapter opens every connection with an explicit
`PRAGMA synchronous` (default `SqliteSynchronous.Full`) instead of relying on the native build's compile-time
default. So "blocks until durable" means the commit is fsynced to the write-ahead log before `Append` returns, and an
acknowledged append survives an OS crash or a power loss. For a store it can rebuild, a consumer that prefers
throughput to power-loss durability may set `SqliteDatabaseOptions.Synchronous = SqliteSynchronous.Normal`.

**macOS needs one more barrier.** On macOS a plain `fsync()` returns once the data reaches the drive's write cache,
not the storage itself; a true flush needs Apple's `F_FULLFSYNC`. So the adapter also sets `PRAGMA fullfsync=ON` by
default (`SqliteDatabaseOptions.FullFsync`, default `true`). With it, "survives power loss" holds on all three
operating systems. It does nothing on Linux and Windows, whose `fsync` already flushes, and matters only at the
synchronous levels that fsync. Measured on an Apple M4 Max: about 69 µs per append without it, about 4.3 ms with it.
Turn it off only to trade macOS durability for append throughput on a store you can rebuild.

**Journaling is configurable for storage that is not a local disk
([ADR-0028](../adr/0028-configurable-journaling-network-fs-guard.md)).** `SqliteDatabaseOptions` exposes
`JournalMode` (default `Wal`), `LockingMode` (default `Normal`) and `MmapSize`. WAL stays the default and is correct
on a local disk, but it is **unsafe on a network filesystem** (SMB, CIFS, NFS). So opening in `Wal` mode on a path
detected to be on a network share is **refused** with a typed, actionable error. Detection uses the managed
`DriveInfo` and is best-effort. A probe that errors is treated as local unless `FailClosedOnNetworkProbeError` is
set ([ADR-0045](../adr/0045-network-probe-fail-closed-opt-in.md)). `AllowWalOnNetworkFilesystem` opts out of the
refusal and writes a hard warning to `LogSink` instead. The recommended profile for a network share is one long-lived
writer with `JournalMode = Truncate` and `LockingMode = Exclusive`; under `Exclusive` the store routes reads through
the gated writer connection (a single connection, as for `:memory:`). The tamper-evident chain is byte-identical in
every journal mode, because it hashes the stored bytes, not the journal.

The hot-path capture sink (`IEventSink`), which never blocks and never throws, drains into an `IEventWriter` behind
the scenes (ADR-0002).

### `IAsyncEventWriter`: the async, durable, throwing write port

The awaitable durable write port ([ADR-0058](../adr/0058-async-writer-and-read-surface.md)) for async hosts, such as
an MCP server, a web handler or an agent runtime. `AppendAsync(data)`, `AppendAsync(data, expectedStreamVersion)` and
`AppendAsync(batch)` each return a `Task` that completes **only when the event is durably written**, and **faults**
with the underlying exception (including `ConcurrencyException`) on failure. Two shapes implement it:

- **`DurableChannelWriter`** (`Metatron`), for a long-lived process that is the only writer. It queues each append
  for one background writer and completes a per-append `TaskCompletionSource` once the row is durable; the blocking
  fsync runs on that one draining thread. When the queue is full it **waits for a free slot and never drops**
  (unlike `IEventSink`). A `CancellationToken` cancels only the wait to enqueue, never an append already accepted.
- **`SqliteEventStore` and `InMemoryEventLog`**, the per-operation stores
  ([ADR-0073](../adr/0073-async-durable-append.md)), for an async host that runs as **several processes**, or that
  opens a new store per write under its own cross-process lock: open the store, `await AppendAsync(...)`, dispose.
  The SQLite store reads the committed chain head **fresh on each call, under `BEGIN IMMEDIATE`** (never a cached
  head), so it is as safe across processes as the synchronous `Append` (ADR-0032). It runs that same synchronous
  append on a **dedicated thread, not a pool thread** (`TaskCreationOptions.LongRunning`), so the caller's pool
  thread is never blocked through the fsync. The in-memory double appends under its lock and returns a completed
  `Task`, because it has no I/O to offload. A token already cancelled before the write writes nothing.

None of the three uses `Task.Run` to fake asynchrony or starves the thread pool on the fsync. Ordering and
determinism match the synchronous path: the assigned sequence and the written bytes are exactly what `Append`
produces, so the replay oracle is unaffected. See [Writer modes](#writer-modes-which-writer-to-use) below.

### `IEventLog`: the read (replay) port

All reads return `IReadOnlyList<EventEnvelope>` in **ascending `Sequence` order**. The folds that page through
`ReadFrom(after, limit)` (the replayer and the catch-up pump) refuse a page that is null or out of order, naming the
read port, rather than fold it.

| Member | Contract | Decision |
| --- | --- | --- |
| `long LastSequence` | The highest assigned sequence, or `0` when the log is empty. | ADR-0001 |
| `ReadFrom(long afterSequence = 0)` | Every event with `Sequence > afterSequence`; `0` reads the whole log. The basis of full replay and replay-to-sequence. | ADR-0001 |
| `ReadFrom(long afterSequence, int limit)` | A **bounded** forward page: at most `limit` events with `Sequence > afterSequence`. `limit <= 0` returns an empty list. | ADR-0005 |
| `ReadStream(string streamId, long afterSequence = 0)` | Every event in `streamId` with `Sequence > afterSequence`, in order. `streamId` is compared **ordinally** and is opaque to Metatron. A null `streamId` throws `ArgumentNullException`. | ADR-0005 |
| `ReadLatest(int count)` | The newest `count` events: a **bounded tail read**, never a scan followed by a take, returned **ascending** (oldest first). Returns at most `min(count, total)`; `count <= 0` returns an empty list. | ADR-0005 |
| `ReadStreamLatest(string streamId, int count)` | Up to the newest `count` events of `streamId`: a **bounded tail read of one stream** (cost O(`count`), never a scan of the whole stream), returned **ascending**. It is `ReadLatest` narrowed to one stream. Returns at most `min(count, stream length)`; `count <= 0`, or an unknown or empty stream, returns an empty list. A null `streamId` throws `ArgumentNullException`. | ADR-0077 |
| `ReadByCorrelation(string correlationId)` | Every event carrying `correlationId`, ascending, **across all streams**: the cause-and-effect tracing read, served by an index (never a scan). Events with no correlation are excluded; a null `correlationId` throws `ArgumentNullException`. A read port like `ReadStream`, deliberately **not** a query language. | ADR-0057 |
| `EventEnvelope? ReadById(string id)` | The one event whose opaque `Id` equals `id`, or `null`: an O(1) lookup on the unique id index, used to follow a `CausationId` back to the event that caused it. A null `id` throws `ArgumentNullException`. | ADR-0057 |
| `EventEnvelope? ReadBySequence(long sequence)` | The one event at global position `sequence`, or `null`: an O(1) seek on the `sequence` primary key, the by-position twin of `ReadById`. Sequences are 1-based, so `sequence <= 0`, a position past the head, or one removed by truncation returns `null` (it never throws). | ADR-0077 |
| `long StreamVersion(string streamId)` | The stream's version; see [metatron-expected-version.md](./metatron-expected-version.md). | ADR-0013 |

**`afterSequence` is an exclusive lower bound** everywhere: it is a cursor, the sequence you last saw. The `limit`
and `count` guards turn non-positive values into an empty list rather than throw. That also avoids SQLite's rule
that a negative `LIMIT` means no limit, so the read stays bounded.

`ReadStreamLatest` and `ReadBySequence` are **default interface methods** with a fallback that delegates to the older
reads, so an external `IEventLog` implementation compiles unchanged. Both shipped stores override them with the
index-served queries below. They are **synchronous only**: a bounded tail read and a point read have nothing to
stream, like `ReadLatest` and `ReadById`, so they have no async twin.

### `IAsyncEventLog`: the async streaming read port

The asynchronous twin of the forward, per-stream and correlation reads
([ADR-0058](../adr/0058-async-writer-and-read-surface.md)), for folding a large log without blocking. All three
methods stream events in ascending `Sequence` order: the same set the synchronous read returns, as of the head seen
when enumeration begins.

| Member | Contract |
| --- | --- |
| `IAsyncEnumerable<EventEnvelope> ReadFromAsync(long afterSequence = 0, CancellationToken = default)` | The async twin of `ReadFrom`: streams every event with `Sequence > afterSequence`. |
| `IAsyncEnumerable<EventEnvelope> ReadStreamAsync(string streamId, long afterSequence = 0, CancellationToken = default)` | The async twin of `ReadStream`. A null `streamId` throws `ArgumentNullException` at the call, not later during enumeration. |
| `IAsyncEnumerable<EventEnvelope> ReadByCorrelationAsync(string correlationId, CancellationToken = default)` | The async, internally paged twin of `ReadByCorrelation` ([ADR-0057](../adr/0057-correlation-causation-read-ports.md)). A correlation can span many events, so this is the bounded-memory path. A null `correlationId` throws `ArgumentNullException` at the call. `ReadById` has no async twin: a single-row lookup has nothing to stream. |

These reads **page internally, with a bound** ([ADR-0060](../adr/0060-bounded-internal-read-paging.md)): peak memory
is one page (1000 events), not O(N), so a cold fold of a million events stays flat. SQLite has no async I/O, so the
benefit is bounded memory, cancellation at page boundaries, and an awaitable shape that fits async hosts. It is
**not** parallel I/O: each page's synchronous read runs on the thread pool, so the caller's async context is not
blocked while it runs. The synchronous `IEventLog` reads are unchanged and remain the right choice for small bounded
reads and the deterministic replay paths.

## Writer modes (which writer to use)

Metatron ships **five** ways to drive a durable `IEventWriter`. Choose by who calls, and by how an append failure
must reach the caller: as an exception, as a faulted `Task`, or as a degradation report
([ADR-0006](../adr/0006-synchronized-event-writer.md), [ADR-0058](../adr/0058-async-writer-and-read-surface.md),
[ADR-0073](../adr/0073-async-durable-append.md)).

| Mode | Type (package) | Concurrency | On failure | Use when |
| --- | --- | --- | --- | --- |
| **Concurrent-safe store** | `SqliteEventStore` (`Metatron.Sqlite`) | Thread-safe (ADR-0012): appends are serialized inside the store, and reads run concurrently on their own connections. See [metatron-thread-safe-store.md](./metatron-thread-safe-store.md). | throws, synchronously | The default: call it from anywhere; no wrapper is needed. |
| **Synchronous, serialized** | `SynchronizedEventWriter` (`Metatron`) | Safe for **concurrent** callers: it serializes them under one lock. | throws, synchronously (the inner exception **propagates**) | Concurrent callers share a consumer-owned `IEventWriter` that is **not thread-safe** (the SQLite store does not need it), **and** each needs an append failure at once. See [its spec](./metatron-synchronized-writer.md). |
| **Async durable (channel)** | `DurableChannelWriter` (`Metatron`, `IAsyncEventWriter`) | Enqueuing never blocks; one background writer drains in order; the queue is **bounded** and applies **backpressure** (it waits for a slot and never drops). | **faults the returned `Task`** with the inner exception (for example `ConcurrencyException`); never drops silently | An async host that is the **only writing process** needs an **awaitable** durable append that **reports failure** (ADR-0058): one MCP server, web handler or agent runtime owning the log. |
| **Async durable (per operation)** | `SqliteEventStore` or `InMemoryEventLog` (`IAsyncEventWriter`) | A store opened per write under the consumer's **cross-process lock**. The SQLite store reads the committed head fresh under `BEGIN IMMEDIATE` and runs the durable append on a dedicated thread, not a pool thread. | **faults the returned `Task`** with the inner exception (for example `ConcurrencyException`); never drops silently | An **async host with several processes** (or any design that opens a new store per operation) needs an awaitable durable append without the long-lived channel writer (ADR-0073). For example: a hook process, an MCP server and a CLI that share one log. |
| **Async fire-and-forget** | `ChannelEventSink` (`Metatron`, `IEventSink`) | Never blocks; one background writer drains in order; the queue is **bounded** (`DefaultCapacity`, 65,536, configurable). | **never throws**: it raises `DegradationOccurred` on a writer failure **and** on a full queue, where it drops the event and reports it. Best-effort, not lossless ([ADR-0041](../adr/0041-bounded-capture-sink.md)). | Hot-path capture, where latency must be near zero and a write failure (or sustained overload) should degrade rather than crash the caller. |

`SynchronizedEventWriter` is a thin decorator: wrap any inner `IEventWriter`, and every `Append` runs under one
private lock. It keeps the synchronous **may-throw** contract: the inner exception propagates, unlike the async sink,
which catches it and reports a degradation.

**One resource only.** `SynchronizedEventWriter` serializes exactly **one** writer resource. A consumer that must
guard the event store **plus a sidecar** together (for example, appending to the log *and* updating a correlation
table in one critical section) keeps its **own lock** over both. Wrapping only the store would leave the sidecar
update outside the critical section. The decorator covers the common single-resource case; it does not make a
multi-resource change atomic.

## Implementations (they must stay interchangeable)

Two implementations of `IEventWriter`, `IAsyncEventWriter`, `IEventLog` and `IAsyncEventLog` ship, and they
**behave identically**, so a consumer can swap one for the other (ADR-0001). Both carry the batch append (ADR-0056),
the async per-operation append (ADR-0073) and the async streaming reads (ADR-0058). Tests enforce the parity
(`EventLogReadsTests.cs`, `EventStoreContractTests.cs`, `AsyncEventWriterContractTests.cs` and
`AsyncEventReadsTests.cs`, under `tests/Metatron.Tests`): the same inputs through both stores give the same
envelopes, including under property-based fuzzing.

### `Metatron.Sqlite.SqliteEventStore`

The encrypted SQLite adapter, in WAL mode, over one long-lived keyed writer connection (`SqliteConnectionFactory`).
Its schema is built by tracked migrations (`SqliteMigrator`, `PRAGMA user_version`). A store that finds a brand-new
log applies them all in one transaction ([ADR-0102](../adr/0102-a-raw-file-key-and-its-in-place-migration.md)). A
store refuses a schema version newer than this release's migrations with `StoreSchemaVersionException` (`StorePath`,
`FoundVersion`, `SupportedVersion`): it stops when it finds that version, and writes no event. A writable open reads
the version after the locking mode and before the journal mode, so a version it finds newer at that read is refused
before the store fetches a key or sets the journal mode, and before any migration. The migrator checks every version
it reads again under its write lock, after the key fetch; a refusal there rolls its transaction back, and a migration
this opener committed before another release committed a newer one stays. At any nonzero version this release knows,
a database with no `events` table holds no Metatron log: the open refuses it with `StoreOpenException`
(`NotADatabaseOrWrongKey`) before the journal mode and before any migration, and changes nothing. A database at version
0 is new and is migrated. The version is checked at open only. The public
`SqliteMigrator.Migrate` refuses no version: on a database newer than its scripts it returns without a change. The
`events` table and its indexes after every migration:

```sql
CREATE TABLE events (
    sequence        INTEGER PRIMARY KEY AUTOINCREMENT,  -- global monotonic position; never reused
    id              TEXT    NOT NULL UNIQUE,
    occurred_at     TEXT    NOT NULL,                   -- round-trip ("O") DateTimeOffset
    stream_id       TEXT    NOT NULL,
    kind            TEXT    NOT NULL,
    payload         TEXT    NOT NULL,                   -- TEXT verbatim, or a BLOB when payload_codec != 0
    schema_version  INTEGER NOT NULL,
    payload_codec   INTEGER NOT NULL DEFAULT 0,         -- migration #2 (ADR-0007): per-row codec marker; 0 = verbatim
    correlation_id  TEXT    NULL,                       -- migration #5 (ADR-0011): opaque causality metadata
    causation_id    TEXT    NULL,
    metadata        TEXT    NULL,
    chain_hash      BLOB    NULL,                       -- migration #6 (ADR-0017): tamper-evident chain; NULL = pre-chain row
    idempotency_key TEXT    NULL                        -- migration #11 (ADR-0066): per-stream dedup key; NULL = off
);
CREATE INDEX ix_events_stream ON events (stream_id, sequence);
-- migration #10 (ADR-0057): partial covering index for the correlation read; rows with no correlation are left out.
CREATE INDEX ix_events_correlation ON events (correlation_id, sequence) WHERE correlation_id IS NOT NULL;
-- migration #11 (ADR-0066): per-stream uniqueness for the dedup key; the partial index skips NULLs, so they never collide.
CREATE UNIQUE INDEX ux_events_stream_idempotency ON events (stream_id, idempotency_key) WHERE idempotency_key IS NOT NULL;
```

The first migration creates the first seven columns and `ix_events_stream`; later migrations add the rest with
`ALTER TABLE`:

- `payload_codec` has `DEFAULT 0`, so older rows stay readable. Transparent compression and the rest of the
  storage-lifecycle surface (`SqliteEventStore.Maintenance`, snapshots) are in
  [metatron-substrate-lifecycle.md](./metatron-substrate-lifecycle.md).
- The three causality columns are nullable with no default, so every older row reads back as null at no storage
  cost.
- `chain_hash` is described in [metatron-hash-chain.md](./metatron-hash-chain.md).
- The correlation index is **partial**, so the common rows with no correlation stay out of it. `ReadById` uses the
  existing `id UNIQUE` index.
- The idempotency key is stored but **not** chained. Its partial unique index is scoped to the stream and skips
  NULLs.

Every read is served by an index; **none scans the table**:

- `ReadFrom` and `ReadFrom(after, limit)`: `WHERE sequence > $after ORDER BY sequence ASC [LIMIT $limit]`, served by
  the `sequence` primary key.
- `ReadStream`: `WHERE stream_id = $s AND sequence > $after ORDER BY sequence ASC`, served by
  `ix_events_stream(stream_id, sequence)` as an index range seek that is already sorted (no sort step).
- `ReadLatest`: `ORDER BY sequence DESC LIMIT $count` walks the primary key backwards and stops at `$count`; the
  result is then reversed in memory to ascending order.
- `ReadStreamLatest` (ADR-0077): `WHERE stream_id = $s ORDER BY sequence DESC LIMIT $count`, served by
  `ix_events_stream` as a **backward** index range scan that is already sorted and stops at `$count`, then reversed
  in memory. O(count), with no table scan and no sort into a temporary B-tree.
- `ReadBySequence` (ADR-0077): `WHERE sequence = $seq LIMIT 1`, an O(1) seek on the `INTEGER PRIMARY KEY` (the rowid
  alias).
- `ReadByCorrelation` and `ReadByCorrelationAsync` (ADR-0057): `WHERE correlation_id = $c ORDER BY sequence ASC`,
  served by `ix_events_correlation` as a sorted range seek. The async twin adds `AND sequence <= $upper [LIMIT $page]`
  and pages with the same keyset cursor (`ReadByCorrelationPages`).
- `ReadById` (ADR-0057): `WHERE id = $id LIMIT 1`, an O(1) lookup on the `id UNIQUE` index.
- `ReadFromAsync` and `ReadStreamAsync` (ADR-0058, ADR-0060): the same forward and per-stream shapes, plus
  `AND sequence <= $upper` (the head captured when enumeration starts) and `LIMIT $page`, looped with a keyset cursor
  (`ReadFromPages`, `ReadStreamRangePage`). A fold streams one bounded page (1000 events) at a time instead of
  loading the whole tail. Same index-served plan, never a scan.

`Append` gets its sequence from `INSERT … RETURNING` on the writer connection, under the store's internal lock. A
batch append (ADR-0056) reads the committed head once, chains the run forward in memory, and commits every row plus
the one head-anchor update in **one** transaction (**one** fsync). Reads run per operation on their own pooled
connections (WAL). The store is thread-safe (ADR-0012); the contract, the measurements and the `:memory:` caveat are
in [metatron-thread-safe-store.md](./metatron-thread-safe-store.md).

**Raw file key ([ADR-0102](../adr/0102-a-raw-file-key-and-its-in-place-migration.md)).** `SqliteDatabaseOptions.RawKey` keys the file with 32 bytes as given, with no key derivation, and
`SqliteEventStore.MigrateToRawKeyAsync` moves an existing log across without changing a row. The contract is in
[metatron-substrate-lifecycle.md](./metatron-substrate-lifecycle.md).

**Read-only open ([ADR-0101](../adr/0101-a-read-only-open-of-an-event-store.md)).** `SqliteDatabaseOptions.ReadOnly` opens
an existing log and changes nothing. Every connection uses `SQLITE_OPEN_READONLY`; the migrations and head-anchor adoption are
skipped; a checkpoint never runs; `NeverMintKeys` is implied. A missing path throws `StoreOpenException` (`CannotOpen`); a
schema other than the one this release reads throws `StoreSchemaVersionException` (`StorePath`, `FoundVersion`,
`SupportedVersion`); and a log needing crash recovery throws `StoreOpenException` (`RecoveryRequired`). Every write path throws
`StoreReadOnlyException` first: `Append` and `AppendAsync`, the whole `Maintenance` door (with `ArchiveSegment`, which writes a
file), snapshot and checkpoint writes, `SqliteTransactionalProjectionPump.RunToHead`, and `RekeyAsync` and
`RestoreFromArchiveAsync` given read-only options. `:memory:`, `LockingMode.Exclusive` and `ReplicationSink` are refused with
it at factory construction. On a WAL log SQLite updates the `-shm` and, when no `-wal` exists, creates an empty `-wal` and a
`-shm`; the database file and any `-wal` with content stay byte-identical (measured; ADR-0101).

### `Metatron.Testing.InMemoryEventLog`

A thread-safe in-memory double with the same monotonic, 1-based semantics. With it a consumer can stand up a working
event-sourced store from the ports alone, with no SQLite. It keeps the events in a `List<EventEnvelope>` in append
order, so the tail is the newest `count` (no reverse needed), and the stream and bounded reads are
`Where`/`Skip`/`Take` over that ascending list: the same results as the SQLite store.

- `ReadStreamLatest` (ADR-0077) is `TakeLast(count)` over the stream's events.
- `ReadBySequence` indexes the list directly at `sequence - 1`: the double never truncates, so positions stay
  contiguous. O(1), no scan.
- A batch append (ADR-0056) validates the whole batch, then appends every event under one hold of its lock
  (all-or-nothing, contiguous).
- The async reads (ADR-0058) take a snapshot under the lock and stream it. The observable contract matches the SQLite
  store; there is no real async I/O to page.
