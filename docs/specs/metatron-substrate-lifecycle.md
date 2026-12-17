# Spec - Metatron storage lifecycle (compression, compaction, snapshots, archive, stats, reclaim)

> The storage operations that let a consumer bound a log that would otherwise grow forever, **without reaching into
> storage**. The *why* lives in [ADR-0007](../adr/0007-substrate-lifecycle.md), with
> [ADR-0064](../adr/0064-snapshot-state-versioning.md) (snapshot state versioning) and
> [ADR-0070](../adr/0070-snapshot-verified-truncation-guard.md) (snapshot-verified truncation guard); this is the
> *what* and *how*. This spec links to the ADRs and does not restate them. The base log ports are in
> [metatron-event-log.md](./metatron-event-log.md).

## Model

The log stays the source of truth and stays append-only. These operations are **maintenance around** the log, not new
write paths. The consumer owns the *policy* (when, and what); Metatron owns the *mechanism* and the *guards*.
Everything opaque stays opaque: payloads and snapshot state are bytes Metatron never inspects.

## Transparent payload compression

| Type (package) | Role |
| --- | --- |
| `IPayloadCodec` (`Metatron`) | The port: `byte CodecId { get; }`, `byte[] Encode(ReadOnlySpan<byte>)` and `byte[] Decode(ReadOnlySpan<byte>)`. A pure byte transform, with no I/O. |
| `ZstdPayloadCodec` (`Metatron.Sqlite`) | The zstd implementation (`ZstdSharp.Port`), `CodecId = 1`, compression level 3 by default. |

- **Opt-in.** Pass a codec: `new SqliteEventStore(factory, clock, ids, payloadCodec: new ZstdPayloadCodec())`, and
  optionally `compressionMinBytes` (default `256`, because tiny payloads are not worth compressing).
- **A marker per row.** The `events.payload_codec` column holds the codec id; `0` means stored verbatim, as TEXT. A
  non-zero marker means the `payload` cell holds that codec's compressed **BLOB**. SQLite types columns per row, so one
  column can hold TEXT or a BLOB. `0` is reserved forever. Published codec ids are a compatibility contract, so old
  rows and old archives stay readable when codecs change. A row whose marker matches no configured codec throws a
  loud `InvalidOperationException`; it is never silently corrupted.
- **Invisible to readers.** Reads always return the original payload string, so folds, replay and serialization do
  not change.
- **Order with encryption.** The payload is compressed **before** SQLite's page-level encryption (compressing
  ciphertext would not shrink it), so compression and encryption work together.

## Encryption at rest fails closed ([ADR-0035](../adr/0035-fail-closed-encryption-at-rest.md))

Metatron is described as encrypted at rest, so opening a **file-backed** store **fails closed** rather than writing
plaintext without a word:

| Condition | Behavior |
| --- | --- |
| A file path and a `Password` (for example, one derived from a key provider) | Encrypted; it opens normally. |
| A file path and a `RawKey` of exactly 32 bytes ([ADR-0102](../adr/0102-a-raw-file-key-and-its-in-place-migration.md)) | Encrypted with the key as given, with no key derivation; it opens normally. A log created with a `Password` must be migrated first. |
| A file path, no `Password`, and `AllowUnencryptedAtRest = false` (the default) | **Refused** when the `SqliteConnectionFactory` is constructed, with an `InvalidOperationException` that names the file, the risk (every payload in plaintext) and the two remedies. The check runs **before any connection opens**, so a refusal never creates a file. |
| A file path, no `Password`, and `AllowUnencryptedAtRest = true` | A plaintext file, explicitly accepted; it opens. Only for data that is not sensitive, can be rebuilt, or is thrown away. |
| Exactly `:memory:`, or `file::memory:` with an optional `?query` (for example `file::memory:?cache=shared`) | **Exempt**: it never persists, so nothing is at rest to expose. |

An empty `Password` counts as **no** password and is refused like `null`, so an empty string cannot open a plaintext
file by accident. The in-memory match agrees exactly with SQLite
([ADR-0092](../adr/0092-in-memory-means-what-sqlite-opens-as-memory.md)): `:memory:?cache=shared` without the `file:`
scheme, a different letter case, or extra path text is a file on disk to SQLite, so it is guarded like any other
file. "No `Password`" in this table means no `RawKey` either. A `RawKey` of any other length, or a `RawKey` together with a
non-empty `Password`, is refused with an `ArgumentException` when the factory is constructed, before any file is touched.

**Proof that encryption engaged.** A `Password` or `RawKey` is necessary but not enough: a SQLite native library that cannot
encrypt ignores `PRAGMA key` and writes plaintext. So after the migrations have written page 1, the store reads page 1
as it lies on disk, with no key, and **fails closed** if a `Password` was set but the page reads as a plaintext SQLite
page (its header starts with the cleartext magic `SQLite format 3\0`), which proves the key never engaged. A `RawKey`
gets the same check. It checks
the page, not a PRAGMA, because no PRAGMA tells the two cases apart: `PRAGMA cipher` reports the configured cipher on a
connection with no key too, and `cipher_version` returns no row. The page is read through SQLite's own file layer with
`immutable=1` (read-only, no locks, the main file alone, never the write-ahead log), never with a handle of the
store's own: on Linux and macOS closing such a handle would release the locks the store's connection holds
([ADR-0096](../adr/0096-an-unencrypted-store-reads-through-sqlites-own-file-layer.md)). The check does nothing without
a password, for `:memory:` or for a `file:` URI data source, and never refuses wrongly: a file shorter than the
100-byte header, or a page it cannot read, counts as "cannot disprove encryption". The full rationale is in ADR-0035.

**Which file layer opens the file ([ADR-0096](../adr/0096-an-unencrypted-store-reads-through-sqlites-own-file-layer.md)).**
SQLite reaches the disk through a VFS (its file layer). The bundle makes SQLite3MultipleCiphers' VFS the default; it
decrypts pages, and in the pinned 2.3.3 it reports a failed read as a success.

| Store | File layer | Data source SQLite receives |
| --- | --- | --- |
| A file path and a `Password` or `RawKey` | SQLite3MultipleCiphers (the default), which decrypts | A `file:` URI carrying `?cipher=chacha20` (ADR-0063). `%`, `?`, `#`, a space and control characters are escaped as their UTF-8 bytes; a backslash becomes `/` on Windows only. A path whose URI path starts with `//` (UNC `\\server\share\...`, device `\\?\...`, `\\.\...`) is written after an empty authority, `file:////server/share/...` |
| A file path, neither key | SQLite's own: `win32` on Windows, `unix` on every other system, set with the `Vfs` connection keyword | The raw path. A consumer's own `file:` URI is passed as given, and a `vfs=` parameter in it wins |
| In memory | The default | Unchanged |

Both layers use the same locks, the same `-shm` WAL index and, without a key, the same bytes, so a store on one layer
works beside a connection on the other (a process on an older Metatron, the inspector, the consumer's own SQLite
code). The offline re-key opens its unkeyed connections on SQLite's own layer too, except the one that adds a key to a
plaintext copy, because `PRAGMA rekey` exists only on SQLite3MultipleCiphers' layer.

**A raw file key ([ADR-0102](../adr/0102-a-raw-file-key-and-its-in-place-migration.md)).** `SqliteDatabaseOptions.RawKey` skips the PBKDF2 derivation that `Password` runs on every connection
open. The factory applies it with the native `sqlite3_key_v2` call, framed as `raw:` and the 32 bytes, so it is never in a
connection string, a `PRAGMA` or a trace. A raw-key store never pools connections, because the pool is keyed by a connection
string that holds no key. A wrong raw key is `StoreOpenException` with `NotADatabaseOrWrongKey`. The factory's copy is zeroed
when its last store closes or fails to open (ADR-0038), and a zeroed factory refuses to open.

`SqliteEventStore.MigrateToRawKeyAsync(source, rawKey)` moves a log to a raw key, or from one raw key to another. It takes
SQLite's exclusive lock on one connection, switches the file out of WAL, which moves every committed frame into the database,
hashes every table, calls `sqlite3_rekey_v2`, and then reopens under the new key to compare the hash and run `quick_check`
before restoring the journal mode. It changes only the file key: the chain, the wrapped stream keys, the idempotency keys and
the replay stay as they are. The re-key keeps the file's key-derivation salt, and SQLite's rollback journal is the commit point,
so a process killed at any moment leaves a complete log under exactly one of the two keys ([ADR-0104](../adr/0104-a-raw-key-migration-keeps-the-salt.md)).
A connection that still holds the log makes it fail with `StoreBusyException` and change nothing. A run on a log that is already
migrated reports `Performed = false`. So does a run that repairs a store an interrupted migration under 0.53.0 to 0.54.1 left
under neither key: it proves a copy without the journal under the new key, then deletes the journal, and a failed proof changes
nothing. `RekeyAsync` refuses a `RawKey` on either side.

**A new log's schema** is created in one transaction, one commit, when the store finds version 0 under the write lock
([ADR-0102](../adr/0102-a-raw-file-key-and-its-in-place-migration.md)). A failure rolls all of it back to version 0. An existing log still migrates one step at a time.

**Windows path shapes.** The network WAL guard (ADR-0028) judges a verbatim or device path to a drive
(`\\?\C:\...`, `\\.\C:\...`) by that drive, so a local one runs WAL with the default options; `\\server\...`,
`\\?\UNC\...` and any other device path count as a network share. A verbatim path whose ordinary spelling Windows
normalises to another path (a folder or file name that ends in a dot or a space, a `.` or `..` folder) is refused when
the factory is constructed, with an `ArgumentException` naming the file SQLite would open instead: SQLite normalises
the path on either layer.

**A `file://` authority.** A data source that starts with `file://` and whose authority, the part up to the next `/`,
is neither empty nor `localhost` is refused when the factory is constructed, with an `ArgumentException` that shows the
data source up to its query. SQLite refuses such a URI with an error that repeats the authority, and with no `/` after
`file://` the authority holds the query. The encryption guard runs first: with no `Password` or `RawKey` and
`AllowUnencryptedAtRest` false, the default options, such a data source gets the refusal of an unencrypted file, an
`InvalidOperationException` that also shows the data source up to its query.

**A refused read.** When the operating system refuses to read or write the file (another process has locked part of
it, which Windows enforces; the process lacks permission; the disk or network share failed):

| Where | What the caller gets |
| --- | --- |
| An append or a read that reads or writes the open file (`IEventLog`, the maintenance door, the snapshot and checkpoint stores) | `StoreFileAccessException` (an `IOException`) naming the file and the cause, with what to do; the `SqliteException` is its inner exception; the cause is its `Cause` |
| Opening the store (`SqliteConnectionFactory.Open`, the `SqliteEventStore` constructor), and a read whose own connection cannot open the file (a missing permission, most often) | `StoreOpenException` with `Failure = CannotOpen` and the same message; the cause is its `FileAccessCause` |
| An append that cannot create its rollback journal (`JournalMode = Delete`) | not classified yet: the `SqliteException` itself |

**The cause as a value ([ADR-0098](../adr/0098-a-refused-file-access-carries-its-cause.md)).** `StoreFileAccessCause`
is named only from an error the operating system gave the store's own open or read of the file, which the store
attempts on Windows alone, for a file path (never a `file:` URI or an in-memory store):

| Cause | When |
| --- | --- |
| `Locked` | Windows: the store's own open or read got `ERROR_LOCK_VIOLATION` (another handle locked a byte range) or `ERROR_SHARING_VIOLATION` (another handle has the file open without read sharing). The one cause worth a retry |
| `PermissionDenied` | Windows: the store's own open or read got `ERROR_ACCESS_DENIED` (a directory at the path is skipped, since Windows refuses a directory the same way) |
| `NotDetermined` | Everything else: always on Linux and macOS (locks there never refuse a read, and `SqliteException` does not carry the `errno`); on Windows when the store's own open and read succeed by the time it looks, or fail for another reason; and every failure that is not a refused access |

On Windows the store also looks when SQLite reports `SQLITE_CANTOPEN` at open, which its `win32` layer returns alone
after retrying a lock or a denied access: it opens the database file, `-wal` and `-journal` with SQLite's sharing, reads
nothing, and names a lock or a denied access; otherwise the general "could not be opened" error stands. A read whose own
connection cannot open this way throws that `StoreOpenException`, with the cause. The offline re-key and the
replication base reader report without a cause.

`SQLITE_IOERR` is always reported this way, with a message worded by its extended result code: a read (a lock or a
transient disk error; retry), a write or flush (check the storage before retrying), or another operation. What else
is covered depends on the store and the system:

| Store | Windows | Linux and macOS |
| --- | --- | --- |
| Unencrypted | A refused read is `SQLITE_IOERR` from SQLite's own layer: never data the read did not receive | The same for a disk error; no lock refuses a read |
| Encrypted | The unfilled page fails its authentication tag, so SQLite reports `SQLITE_CORRUPT` (`SQLITE_NOTADB` for page 1). Before that stands, the store reads the file itself with SQLite's sharing (page 1 for `SQLITE_NOTADB`, else the whole file, plus the `-wal` and `-journal` when present), skipping SQLite's 512 lock bytes at offset `0x40000000`; a read still refused is reported as above. That check is the only guard: a lock released before it leaves SQLite's error, so retry before restoring from a backup | The store never reads the file itself (closing its handle would release its connections' locks), so a disk error reads as `SQLITE_CORRUPT` until the bundle carries the upstream fix |
| Named by a `file:` URI | Not checked: an encrypted store reports a refused read as SQLite does | As on Windows |

A file checked once is not read again for the same failure. The check runs only after a failure, outside the write
gate and after the read connection is released.

### Several openers of one new password store ([ADR-0136](../adr/0136-a-password-open-that-meets-another-creators-salt-opens-once-more.md))

A password store keeps the salt of its key in the first 16 bytes of the file. An open that was keyed while the file was
still empty holds another salt than the one the file's creator wrote, and meets `SQLITE_NOTADB`. A password-keyed open
that fails as a wrong key or a foreign file releases its connection and opens once more, and reports a second such
failure. A file that another program has locked on Windows is reported as locked and is not opened again. A store with a
raw key, or with none, opens once.

## The maintenance door: `ICompactionMaintenance`

Reached only through `SqliteEventStore.Maintenance`, and kept off the everyday append and read ports on purpose.

| Member | Contract |
| --- | --- |
| `void RewritePayload(long sequence, string newPayload)` | Compaction: replaces a stored payload in place and keeps `id`, `sequence`, `occurred_at`, `kind` and `schema_version`. It re-encodes the payload with the configured codec. It throws if no event exists at `sequence`. |
| `PayloadRewriteProgress RewritePayloads(IEnumerable<PayloadRewrite> rewrites, PayloadRewriteOptions? options = null, IProgress<PayloadRewriteProgress>? progress = null, CancellationToken cancellationToken = default)` | **Batched compaction with a bounded lock hold** ([ADR-0086](../adr/0086-batched-payload-rewrite.md)): the `RewritePayload` contract for many rows (only the payload bytes and their codec change). See [Batched rewrite](#batched-rewrite) below. |
| `long TruncateBelow(long keepFromSequence, long coveredThroughSequence)` | Scavenge: deletes the events with `sequence < keepFromSequence`. **The consumer vouches for coverage** ([ADR-0070](../adr/0070-snapshot-verified-truncation-guard.md)): it refuses (throws) unless `coveredThroughSequence >= keepFromSequence - 1`, but checks only the **number**; it trusts the caller that those snapshots exist. Pass the lowest snapshot watermark across **all** your projections. Returns the number of events removed. Use it only when you have already proven coverage; otherwise prefer the verified overload below. |
| `long TruncateBelow(long keepFromSequence, IReadOnlyCollection<string> coveredProjections)` | **Snapshot-verified scavenge** (ADR-0070): before it deletes anything, it reads the snapshot rows and confirms **every** named projection is covered through `keepFromSequence - 1`. Otherwise it refuses, names the projection, and deletes nothing. It is the write-side counterpart of the read-side guard in [ADR-0048](../adr/0048-rebuild-carries-the-truncation-guard.md). An empty list throws `ArgumentException`. When `keepFromSequence <= 1` nothing is dropped, so no coverage is needed. |
| `ArchiveResult ArchiveSegment(long fromSequence, long toSequence, bool allowPlaintextExport = false)` | Exports `from..to` (inclusive) to `<db>.seg-<from>-<to>.ndjson.zst` beside the database, and returns the path, the requested lower bound, the counts, and as `ToSequence` the highest event the archive holds (0 when it holds none). A lower bound at or below 1 starts at the log's first event. On a writable store, a data source that is a SQLite `file:` URI, other than an in-memory one, is refused with `ArgumentException` before any file is named; a read-only store throws `StoreReadOnlyException` first. On a store encrypted at rest (a `Password`, payload encryption, or both) it refuses unless `allowPlaintextExport` is true, because the archive holds decoded plaintext (see [metatron-crypto-shredding.md](./metatron-crypto-shredding.md)). The export is staged under a new name, `<archive>.<8 characters>.<3 characters>.partial`, whose middle is the random name `Path.GetRandomFileName` makes (lowercase letters and digits), and published only if no file is at the archive's name. A staging file the call could not delete is a plaintext copy of an export: delete it only while no `ArchiveSegment` of that range runs, and only when its name has exactly that form. A file already there is never changed: when it holds exactly the events of this export, the call returns it; otherwise it throws `IOException`. When the log holds none of the range, that file is the only copy of the range: keep it. When the log holds events of the range, the refusal says to move the file aside and keep it, because it can hold events the log no longer has, then archive the range again. |
| `StorageStats GetStorageStats()` | `DatabaseFileBytes` (`page_count * page_size`), `WalFileBytes`, `EventCount`, `LowestSequence`, `HighestSequence`. |
| `IReadOnlyList<StreamSize> GetStreamSizes()` | Per stream: `EventCount` and `PayloadBytes` (as stored, after compression). |
| `void Reclaim()` | `PRAGMA main.wal_checkpoint(TRUNCATE)`, `VACUUM`, then `PRAGMA main.wal_checkpoint(TRUNCATE)` again: returns freed pages to the OS after a truncation, and returns only when the last checkpoint reported busy 0. In WAL mode that checkpoint has truncated the `-wal`; a store not in WAL mode has no `-wal`, and its checkpoints report busy 0. When a checkpoint reports busy, because another connection was reading the database or running its own checkpoint, it throws `StoreBusyException`; close that connection and run it again. `SqliteDatabaseOptions.BusyTimeoutMs` sets how long each checkpoint waits for it. It is also the step that completes erasure after a crypto-shred ([ADR-0037](../adr/0037-secure-delete-freelist-scrub.md)): with `secure_delete=ON` set on every connection, it drops the freelist, so a forgotten wrapped key cannot be recovered from the file. It is refused while durable replication runs. |

The same door carries `ShredStreamKey`, `RevokeScopeKey`, `ShredKeyScope` and `RevokeKeyScope` (see
[metatron-crypto-shredding.md](./metatron-crypto-shredding.md)) and `RechainLog` (see
[metatron-hash-chain.md](./metatron-hash-chain.md)).

**Archive, then drop**: `var archive = ArchiveSegment(1, w)` then `TruncateBelow(archive.ToSequence + 1, w)`, where
every projection is snapshot-covered through `w`. Archives are read-only history (`SegmentArchive.Read(path)` reads one
back). Sequences are fixed global positions; archived events are never appended to a live log again. When
`ArchiveSegment` throws, do not run the `TruncateBelow`: the range has no new archive.

### Batched rewrite

- **How it walks.** A rolling cursor walks up from the lowest rewrite to the head, in short transactions bounded by
  `MaxRowsPerTransaction` (default 10,000) and by a target hold time, `MaxTransactionDuration` (default 200 ms,
  including the commit, through a running estimate of the commit cost). Work ends on a 128-row page boundary. The
  whole call re-chains the suffix **once**.
- **Between transactions** the lock is free, and a log that verified before the call still verifies. It carries one
  authenticated re-chain marker; see
  [metatron-hash-chain.md](./metatron-hash-chain.md#bounded-re-chain-and-the-re-chain-marker-adr-0086).
- **Input.** Sequences must be strictly ascending and must exist. The input is streamed and read only between
  transactions, never under the lock, with a read-ahead of at most 4,096 rewrites.
- **Not atomic as a whole.** A failure, a crash or a cancellation (checked only between transactions) keeps the
  committed work. To resume, call again with the rewrites above `LastRewrittenSequence`, or with an empty sequence to
  finish a pending re-chain.
- **One walk at a time.** A walk that finds its break moved by another store instance or process stops with a typed
  error, and the other walk continues.
- **Pre-chain rows.** It is refused on a log that still has rows from before the hash chain; run `RechainLog` first.
- **Audit** it with `Diagnostics.PayloadsRewritten`.

## Snapshots and replay from a snapshot

| Type (package) | Role |
| --- | --- |
| `Snapshot` (`Metatron`) | `ProjectionName`, `ThroughSequence` (the watermark), the opaque `byte[] State`, `CreatedAt`, and the optional `StateVersion` ([ADR-0064](../adr/0064-snapshot-state-versioning.md); default `0`, meaning unversioned). The consumer sets `StateVersion` when it captures the snapshot, from its projection's `ISnapshotable.StateVersion`. |
| `ISnapshotStore` (`Metatron`) | `Save`, `TryLoadLatest`, `TryLoadLatestBefore(name, seq)`, `TryLoad(name, seq)`, `List(name)`, `ListInfo(name)` and `Delete(name, seq)`. `TryLoadLatestBefore` returns the snapshot with the highest watermark `<= seq`, reading **only** that one blob ([ADR-0047](../adr/0047-snapshot-resume-reads-one-blob.md)); it is the bounded read the resume path uses instead of `List`. `List` loads every blob. `ListInfo` returns the same snapshots, in the same order, as `SnapshotInfo` metadata without the blobs ([ADR-0087](../adr/0087-snapshot-metadata-listing-and-package-docs.md)); use it for retention and size reports. `ListInfo` is a default interface method built on `List`, so a third-party store keeps compiling; the SQLite and in-memory stores override it to skip the blobs. |
| `SnapshotInfo` (`Metatron`) | One stored snapshot's metadata without its state blob: `ProjectionName`, `ThroughSequence`, `CreatedAt`, `StateVersion`, and `StateLength`, the blob's size in bytes (ADR-0087). |
| `ISnapshotable` (`Metatron`) | A projection capability: `byte[] CaptureState()`, `void RestoreState(byte[])`, and `int StateVersion` (ADR-0064; the default implementation returns `0`). The consumer owns the byte encoding, and bumps `StateVersion` when the state's shape or the fold logic changes. |
| `SqliteSnapshotStore` (`Metatron.Sqlite`) | Stores snapshots in the `snapshots` table of the **same encrypted database** (created by migration #3; `state_version` added by #12). It is built from a `SqliteEventStore`. `Save` and `Delete` are single autocommit statements that go through the store's write lock on its writer connection, the same lock `Append` takes, so each waits for, and holds up, an append for one statement. Reads run on their own per-operation connections, except on `:memory:` stores and stores with `Exclusive` locking, where reads also take the write lock. `ListInfo` selects `length(state)` and never the `state` column. |
| `InMemorySnapshotStore` (`Metatron.Testing`) | A deterministic in-memory double with the same semantics. |
| `Replayer.RebuildFromSnapshot(projection, snapshots, throughSequence)` (`Metatron`) | Restores the newest snapshot with `ThroughSequence <= throughSequence` (through `TryLoadLatestBefore`, one blob), then folds only the events after that watermark. It falls back to a full `Rebuild` when the projection is not `ISnapshotable` or no usable snapshot exists. It **refuses** a snapshot whose `StateVersion` differs from the projection's current `ISnapshotable.StateVersion`, with `SnapshotStateVersionMismatchException` (ADR-0064); see [State versioning](#state-versioning) below. |

**Correctness.** Restoring a snapshot taken at watermark `w` and folding `w+1..n` gives the same deterministic state as
folding `1..n` from empty. After a truncation removed the prefix, the snapshot is the *only* way to reach that state.
The committed replay golden `snapshot-truncate.ndjson` (`SnapshotOracleTests`) proves it, and also checks that a plain
rebuild over the truncated log **cannot** reach the full state.

### State versioning

A snapshot is an opaque blob. When a projection's state shape or fold logic changes, it could silently restore a blob
in the old format into the new code and go on folding state that is wrong but looks plausible. To prevent that,
`Snapshot` and `ISnapshotable` carry an optional `StateVersion` ([ADR-0064](../adr/0064-snapshot-state-versioning.md)).
The consumer stamps it when capturing, and bumps it on a breaking change. On restore, the replayer compares the stored
version with the projection's current `ISnapshotable.StateVersion`. On a mismatch it **refuses loudly** with
`SnapshotStateVersionMismatchException`, and the consumer recovers with a full `Rebuild` from the events (the same
fail-closed stance as ADR-0048).

The default `0` means unversioned. A snapshot written before versioning existed, or a consumer that never overrides
the version, keeps restoring as before (both sides are `0`, so they match). A mismatch after a truncation is a dead
end by nature: the snapshot is refused **and** the rebuild then throws `TruncatedHistoryException`. Both throw rather
than guess. Migration #12 adds `state_version` with `DEFAULT 0`, so existing snapshot rows fill in as unversioned.

## Observability

Metatron provides diagnostic `IEvent` records that a consumer appends to its own log or trace, so maintenance is
audited and never silent: `Diagnostics.PayloadRewritten`, `PayloadsRewritten` (one record for a batched rewrite,
ADR-0086), `LogTruncated`, `SnapshotTaken` and `SegmentArchived`.

## Schema (added by migrations, tracked with `PRAGMA user_version`)

```sql
-- migration #2: per-row codec marker (0 = stored verbatim). DEFAULT 0 keeps existing rows readable.
ALTER TABLE events ADD COLUMN payload_codec INTEGER NOT NULL DEFAULT 0;

-- migration #3: the snapshot store, inside the same encrypted database file.
CREATE TABLE snapshots (
    name             TEXT    NOT NULL,
    through_sequence INTEGER NOT NULL,
    state            BLOB    NOT NULL,   -- opaque; Metatron never inspects it
    created_at       TEXT    NOT NULL,
    PRIMARY KEY (name, through_sequence)
);

-- migration #12: snapshot state version (ADR-0064). DEFAULT 0 = unversioned; existing rows fill in with it.
ALTER TABLE snapshots ADD COLUMN state_version INTEGER NOT NULL DEFAULT 0;
```

A database opened by a newer Metatron applies, in order, every migration it has not yet applied; the list is
append-only.
