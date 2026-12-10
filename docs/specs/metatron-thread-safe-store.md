# Spec - Metatron thread-safe SQLite store

> `SqliteEventStore`'s concurrency contract. The *why* lives in [ADR-0012](../adr/0012-thread-safe-reads.md); this
> is the *what* and *how*. The base log surface is in [metatron-event-log.md](./metatron-event-log.md).

## The decision: a store that is concurrent by itself

ADR-0012 weighed two designs: make the store itself safe for concurrent use, or ship a facade that locks every call.
It preferred the first if measurements of the append path showed no loss, and they did, so the store is concurrent by
itself and the facade was never built.

Measured on the maintainer's machine: a Release build, a temporary database file with a `Password` and connection
pooling, the median of 5 batches of 2,000 appends after 1,000 warm-up appends. The harness is
`tests/Metatron.Tests/Measurements/AppendReadMeasurements.cs`; it runs only with `METATRON_MEASURE=1`, and its class
documentation gives the command.

| Path | Before (0.8.0: one shared connection) | After (0.9.0: this design) |
| --- | --- | --- |
| Append | 1152.3 µs per append | **1025.5 µs per append** |
| Replay (a full read of 11,000 events) | 23.9 ms | **16.9 ms** |
| Bounded reads (`ReadLatest(100)` or a page, per operation) | 210.2 µs | **167.4 µs** |

Equal or better on every path. An append is dominated by its fsync; the small gain comes from `RETURNING`, which
removes one statement per append.

## The contract

**Every member of `SqliteEventStore`, `SqliteSnapshotStore`, `SqliteCheckpointStore` and the maintenance door is safe
for concurrent use.** How:

- **One long-lived writer connection, behind a lock.** Every change (append, snapshot and checkpoint writes, payload
  rewrite, truncation, reclaim) goes through a private `Lock` over that connection, because a `Microsoft.Data.Sqlite`
  connection is not thread-safe itself. Payload encoding (zstd) runs *outside* the lock, so concurrent appenders
  compress in parallel. Stamping the id and the time runs *inside* it, so id order matches sequence order.
- **zstd per thread ([ADR-0051](../adr/0051-zstd-codec-pools-per-thread.md)).** The zstd codec keeps **one**
  `Compressor` and one `Decompressor` per thread, instead of putting every encode and decode behind one lock for the
  whole process. So concurrent readers really do decompress in parallel; one global lock made them run one at a time,
  about 5× slower under contention. An instance used by one thread only is the only unit that is unsafe to share.
  Separate ZstdSharp instances share no mutable static state (confirmed by execution).
- **`INSERT … RETURNING sequence`** replaces reading `last_insert_rowid()`, which is scoped to the connection and
  forced the old single-writer assumption. `ExecuteScalar` returns the first column of the first result row, and a
  batch of statements runs up to the first one that returns rows. `RETURNING` needs SQLite 3.35 or later; the bundled
  SQLite3MultipleCiphers build carries a much newer SQLite.
- **Reads run per operation, each on its own connection** from the store's factory. With pooling on, that is a hit in
  the pool: the `Microsoft.Data.Sqlite` pool is keyed by connection string, so the cost of `PRAGMA key` is paid once
  per pooled connection. A store keyed with a `RawKey` never pools ([ADR-0102](../adr/0102-a-raw-file-key-and-its-in-place-migration.md)): the pool key is a connection string that
  holds no key, so each read opens and keys its own connection. WAL gives each read a consistent committed snapshot: readers never block the writer or the
  other way round, and a read during writes always sees a clean prefix of the log.
- **`:memory:` databases.** A second connection to `:memory:` opens a *different, empty* database, and the
  `Microsoft.Data.Sqlite` documentation advises against combining a shared cache with WAL. So in-memory reads run on
  the writer connection, under the lock: correct, only serialized. The class documentation says so.
- **Dispose** closes the writer connection and clears the factory's idle pool, so the database file is released at a
  predictable moment.

## Notes for consumers

- The extension-load hook (`SqliteDatabaseOptions.OnConnectionOpened`) runs for **every read connection**, including
  pooled re-opens of the same physical handle, so it must be safe to run more than once per connection.
- `SynchronizedEventWriter` is not needed over `SqliteEventStore`, which serializes its own appends. The decorator
  remains for consumer-owned writers that are not thread-safe.
- Making a change across several resources atomic (the store plus a consumer-owned sidecar table) stays out of scope,
  where ADR-0006 put it: consumers keep their own lock over both.
- `Reclaim`'s two TRUNCATE checkpoints wait for concurrent readers, and its `VACUUM` for the write lock, up to the
  busy timeout (`SqliteDatabaseOptions.BusyTimeoutMs`, default 30 s). When a reader still holds the write-ahead log
  after that wait, `Reclaim` throws `StoreBusyException`. That is acceptable for a rare maintenance call made on
  purpose.

## Tests

`SqliteConcurrencyTests.cs` (integration tier, deterministic: it checks invariants over joined threads and makes no
timing assertions):

- concurrent appends with no outside lock are complete, contiguously sequenced, and have unique ids;
- `Append` returns exactly the stored row (`RETURNING` is correct);
- readers during writes always see a clean `1..count` prefix;
- snapshot, checkpoint and stats traffic beside appends never fails and ends consistent;
- `:memory:` stores read their own writes;
- the catch-up pump follows a live writer to an exact head, applying each event once.
