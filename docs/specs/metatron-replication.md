# Spec - Metatron durable physical replication

> Durable replication of WAL frames, and restore on boot. The *why* lives in
> [ADR-0029](../adr/0029-durable-physical-replication.md); this is the *what* and *how*. It builds on the storage layer
> ([ADR-0007](../adr/0007-substrate-lifecycle.md)), the tamper-evident chain
> ([ADR-0017](../adr/0017-tamper-evident-hash-chain.md)), encryption
> ([ADR-0018](../adr/0018-crypto-shredding-per-stream-keys.md)) and the in-process notifier
> ([ADR-0015](../adr/0015-in-process-event-notification.md)). Three later decisions refine it: the base snapshot is
> streamed ([ADR-0072](../adr/0072-streamed-raw-db-base-snapshot.md), which supersedes
> [ADR-0059](../adr/0059-streamed-replication-base-snapshot.md)); the pump is driven through the `IEventNotifier`
> port ([ADR-0068](../adr/0068-interface-driven-replication-notifier.md)); and the WAL tail is read from a single
> open of the file ([ADR-0071](../adr/0071-wal-tail-single-open.md)). The base's bytes are read through SQLite's own
> file layer ([ADR-0097](../adr/0097-the-replication-base-reads-through-sqlites-own-file-layer.md)).

## The model (the same as Litestream's)

- **Physical, never logical.** The pump ships SQLite's own `-wal` bytes (encrypted page images) unchanged; it never
  decodes events. So page encryption at rest **and** the tamper-evident chain (hashed over the *stored* ciphertext)
  are preserved byte for byte. A logical ship-and-replay would re-chain the log on restore, which destroys the
  evidence of tampering, and would write plaintext to the archive. Logical replication is not allowed.
- **A generation** is a base snapshot of the `.db` file plus the `-wal` bytes produced after it, until a checkpoint
  resets the WAL and opens the next generation. Generation ids are zero-padded strings, so they sort in order. The
  pump's first generation is numbered one past the highest the sink lists; until a listing succeeds it chooses no
  number, so a retry after a failed listing lists again instead of reusing a generation the sink holds.
- When a sink is configured, the store opens with **`wal_autocheckpoint=0`**, so SQLite never checkpoints behind the
  pump's back (which would reset the WAL salts without the pump seeing it). The pump owns all checkpointing.

## The SQLite WAL format the pump relies on

Checked against the official SQLite file-format specification:

- **WAL header**: 32 bytes. Magic at offset 0 (`0x377f0682` or `0x377f0683`, for a little- or big-endian checksum),
  page size at 8, checkpoint sequence at 12, salt-1 at 16, salt-2 at 20, checksums at 24 and 28.
- **Frame header**: 24 bytes. Page number at 0, commit size at 4 (non-zero means a commit frame), salt-1 at 8, salt-2
  at 12, checksums at 16 and 20. Each frame is `24 + page_size` bytes.
- A frame is valid only if its salts match the header **and** its cumulative checksum matches. **On every checkpoint
  or WAL reset, salt-1 increments and salt-2 gets a new random value**; that salt change is the generation boundary.

Metatron ships the raw bytes and lets **SQLite** validate the checksums on restore: recovery applies the committed
frames and stops at the first invalid one. Metatron reads the WAL header (magic, page size, salts) and each frame
header (commit size, salts), never a checksum or a page (`WalCommitScan`, `WalTail`).

## The pump (`WalReplicationPump`, internal)

- **Wake-up.** It subscribes to the store's `IEventNotifier`: the **port**, not the concrete type (ADR-0068). A
  consumer's own notifier whose `Subscribe` honors the contract drives the pump as well as the shipped
  `EventNotifier` does; only a *missing* notifier is fatal, because `Subscribe` is how the pump wakes up. On each
  notification it reads the head sequence and then the new committed `-wal` bytes past the generation's cursor, **under
  the store's write lock**, and appends them to the current generation. The tail is the WAL header (on a generation's
  first frames) and whole frames that carry the header's salts, up to the last commit frame among them: the frames of a
  transaction that rolled back after spilling into the `-wal` are never shipped, and the scan stops at the first frame
  with other salts. The shipped offset moves by exactly the bytes the sink acknowledged, so a generation's frames file
  is the WAL header plus committed frames of one salt pair, and its length is the offset
  (`ReplicationManifest.CommittedWalBytes`). The pump reads the `-wal` length, the header and the tail through a
  **single open** of the file (ADR-0071). The durable position moves to the head read before bytes the sink then
  acknowledged.
- **Base snapshot: streamed, outside the write lock** (ADR-0072). A generation's base is the **raw `.db` bytes**,
  streamed in chunks to the sink (`PutBaseAsync(Stream)`). It is read outside the write lock: in WAL mode, appends
  touch only the `-wal`, and the pump is the only checkpointer, so the `.db` file does not change while appends keep
  flowing. The read runs inside a **read transaction held for the whole copy and on until the sink acknowledges the
  generation's first frames** (ADR-0130). It pins a consistent WAL snapshot, so no checkpoint, the pump's or another
  connection's, can copy later frames into the `.db` or reset the `-wal` under it: every write after the base stays in
  the `-wal` until it ships. The pump releases it before its own restart and rotation checkpoints and when it stops.
  - **The bytes come through SQLite's own file layer** (ADR-0097). A second connection opens the file read-only on
    the operating system's layer (`unix`, or `win32`), with no key, and never runs a statement. The pump reads the
    file through that connection's file object, so SQLite owns the handle. On Linux and macOS, closing a handle
    releases every lock the process holds on the file; SQLite keeps its handle open until the last lock clears, so
    shipping a base never leaves the store's locks released. A file that becomes shorter during the read is an
    `IOException`, never a short base.
  - **An invariant everything depends on:** the base must be the *raw* bytes, so that it keeps the source's ChaCha20
    key-derivation salt. Only then do the source's physical `-wal` frames decrypt against it on restore. A logical
    copy (such as SQLite's Online Backup API) writes a new database with a *new* salt and silently breaks that. It was
    measured and rejected (ADR-0072).
  - **A side effect to know:** from the base read until the first frames ship, its read transaction pins the WAL, so the
    `-wal` cannot be fully checkpointed until then. On a large database with a high append rate the `-wal` grows for a while,
    then shrinks once the snapshot completes.
- **Rotation**, when the shipped WAL passes `ReplicationCheckpointThresholdBytes`. In **one** hold of the write lock,
  the pump captures the final frames **and** runs `PRAGMA wal_checkpoint(TRUNCATE)`, so no committed frame can slip
  in between the read and the truncation. Only if the checkpoint fully succeeded does it open the next generation,
  whose base is the freshly checkpointed `.db`, streamed outside the lock (ADR-0072). That is safe because the pump
  is the only checkpointer and runs one step at a time. The durable position moves after the new base is acknowledged.
  A concurrent reader that holds the WAL makes the checkpoint report *busy*; the pump then keeps the current generation
  and retries later. Once that reader lets go, SQLite may start the `-wal` again from its first frame at the same
  length, with new salts (a reset), which the next read sees.
- **Restarting a broken generation.** A tail read is *broken* when the `-wal` is shorter than the shipped offset (an
  outside checkpoint truncated it, [ADR-0042](../adr/0042-replication-realigns-on-wal-shrink.md)), or when the header no
  longer carries the salts the generation's frames were read under (a reset), or when a generation that has shipped
  frames finds no header SQLite would read, or when the file ends inside bytes the length read first promised (another
  connection truncated it during the read). Its offset then no longer indexes the bytes it shipped, and a read relative
  to it would skip the frames written since. The pump **restarts the generation** instead. `Reclaim` is already
  refused while replication runs.
- **Every base outside a rotation follows a checkpoint that emptied the `-wal`.** The first generation, a restart
  after a broken read, and a restart after a failed ship each run `PRAGMA wal_checkpoint(TRUNCATE)` in one hold of the
  write lock, then put the `.db` as the new base, then ship the `-wal` from its start. Restore can take a generation as
  soon as it has a base, so the base holds every write the pump shipped before it, writes that add no event (a key
  shred, a payload rewrite) included, and the frames after it are only commits made after it, so no part of them takes
  the restore back below the base. This checkpoint does not wait for readers, so it holds the write lock for no
  longer than the checkpoint itself. When another connection, reading the database or running its own checkpoint, keeps it from emptying the
  `-wal`, the pump puts no base and tries again after a backoff, as a rotation does; replication lags meanwhile, and
  this wait spends none of the pump's attempt budget until the store is closing. Every other failed attempt is retried
  after a backoff, by a restart. The failed attempts add up across passes until a pass's frames and their manifest are
  acknowledged (the start of the pump has a budget of its own), and the failure that spends the budget faults the pump.
- **A durable position above a recorded head is recorded first.** A commit by another store between the head read and
  the tail read is shipped under the earlier head, and a later pass with no new bytes moves the durable position to it.
  Before that move, on a generation that has shipped frames, the pump puts a manifest that records the head.
- **Local appends stay synchronously durable.** Replication is asynchronous, so the durable copy lags by at most the
  tail not yet shipped (reported through replication health, [ADR-0030](../adr/0030-replication-health.md)). A pump
  fault is recorded and never disturbs appends. `Dispose` flushes a final time, so replication is durable up to the
  close. The store reads its head when the close begins, and `GetReplicationStatus` keeps answering after the close
  from what it recorded: the durable position the final flush reached, a fault it hit, and as `LastSequence` the head of
  the latest reading since the close began, the head read then or a later pump capture's, so a healthy final flush
  shows no lag. A head read that fails at close is reported as a fault, after the pump's own.
- **No append or maintenance write commits after that final flush ([ADR-0043](../adr/0043-no-append-past-the-final-replication-flush.md)).**
  `Dispose` sets a `_closing` flag under the write lock **before** the flush. Both append paths and every write through
  `ExecuteWrite` (the maintenance door, key shredding and revocation, snapshot deletion) check it after they take the
  lock and before they run, so a write that races shutdown fails closed (`ObjectDisposedException`) instead of
  committing a row locally that the replica never receives. Three projection writes still commit while the close
  drains the notifier, through `ExecuteProjectionWrite`: `SqliteCheckpointStore.SetPosition`,
  `SqliteTransactionalProjectionPump.RunToHead`'s page commit (the consumer's apply writes and the position) and
  `SqliteSnapshotStore.Save`. One that commits before the pump's final capture reaches the replica; one that commits
  after it does not.
- **Async disposal ([ADR-0082](../adr/0082-async-store-close.md)).** The store also implements `IAsyncDisposable`.
  `DisposeAsync` runs the same teardown but *awaits* the final flush instead of blocking a thread on it, so an
  `await using` host closes with the same durability guarantee without tying up a pool thread. The final flush to a
  slow or remote sink is a real async round trip.

## Restore (`SqliteEventStore.RestoreFromArchiveAsync`)

`RestoreFromArchiveAsync` picks the newest generation that has a base and is complete. It walks the generations newest
first and passes over two kinds, to an older generation below:

- one the sink returns no base for (the port asks a sink to name a base only once its put completed);
- one whose staged copy's `AUTOINCREMENT` high-water mark (the highest sequence the log ever assigned) is below its
  **floor**.

The floor only rises over the walk. It is the highest head a manifest read so far records: the manifest of every newer
generation the walk passed, whether its base was missing or it was passed over. A head a manifest records was durable,
so a restore never publishes below it. A generation with **no manifest** must also reach the head the nearest older
generation with a manifest records: an archive's generation can hold a base that falls short of what was already
reported durable, such as one an earlier pump put from the `.db` as of its last checkpoint, without the frames a kill
kept it from shipping. The high-water mark never falls, so a generation whose events were all truncated
away still reaches every floor recorded before the truncation. Each manifest is read from the sink at most once per
restore, before anything of its generation is staged; a damaged manifest ends the restore. A sink that persists no
manifest records no floor, and gets no pass-over.

When a manifest records a head that no generation with a base reaches, the restore throws `IncompleteRestoreException`
naming that head: the archive records events no base restores, so it never returns "nothing to restore". Any other
failure ends the restore: it never passes over a base that does not open or falls short of its own manifest.

It reads the generation's manifest, then its frames, so the frames hold at least what the manifest records even while a
pump is still shipping. It stages the generation beside the target under a fresh name: the base, **streamed in chunks** from `OpenBaseAsync`
so a full-size base never sits in memory as one array (ADR-0072), and the generation's concatenated frames as that
file's `-wal`. It opens the staged copy, where SQLite applies the frames, checks it against the manifest (below), folds
the frames into the file (`wal_checkpoint(TRUNCATE)`) and closes it, so the copy is one file with no `-wal`. It flushes
that file to disk and renames it onto the `DataSource`, after deleting the target's `-wal`, `-shm` and `-journal`. The
caller then opens the store with the same options and key
providers, and calls `VerifyIntegrity`.

**What a failure leaves.** If the restore throws before the rename, the target's database file is as it was, or still
absent if it was absent, and every staged file it can remove is removed. On Windows a staged file another connection
holds open (one the `OnConnectionOpened` hook keeps) stays beside the target as `<DataSource>.<random>.tmp`; the refusal
for that case names it. When the target's file is not empty and its `-wal` or `-journal` holds writes, restore first folds
those writes into it at `synchronous=FULL`, whatever the caller set, so the file is on disk before the fold truncates the
`-wal`, and deleting its sidecars loses nothing; if it cannot
(the file does not open, or another connection is reading it), it refuses and the target keeps every write. Beside an
absent or empty database file, SQLite reads no `-wal`, so restore only deletes it. If the folder sync after the rename
throws, the restored file is in place but its entry may not survive a power loss. On Windows the rename is written
through to disk before it returns.

**A killed restore can leave its staged copy.** A restore killed before its cleanup runs can leave
`<DataSource>.<8 characters>.<3 characters>.tmp`, and that name with `-wal` and `-shm`, beside the target. The copy is
the archive's database under the same keys, so it still decrypts what a later shred removes from the live file. A later
restore picks a fresh name and leaves it. Remove it as the erasure matrix says
([crypto-shredding](metatron-crypto-shredding.md)).

It **fails closed**: a corrupted base fails to decrypt or open, and SQLite's WAL checksum rejects a tampered frame
(recovery stops at it rather than accept data that is wrong but looks plausible). An empty base is refused with
`IncompleteRestoreException`, and a base shorter than one database page with `StoreOpenException`.

**An incomplete restore fails closed ([ADR-0053](../adr/0053-replication-restore-head-watermark.md)).** A base
restored **without** all its frames is physically consistent but missing events, so it would open at an older state
that `VerifyIntegrity` accepts. When the sink recorded a manifest for the generation, `RestoreFromArchiveAsync` throws
`IncompleteRestoreException` if the staged copy's high-water mark is below `ReplicationManifest.HeadSequence`. The
high-water mark, not the highest sequence still present, is compared: a truncation committed between the pump's head read
and its tail read lowers the highest sequence below the recorded head, but not the high-water mark. When the manifest
also records `ReplicationManifest.CommittedWalBytes` (the length the generation's frames had when the pump wrote it),
restore also throws `IncompleteRestoreException` if the frames are shorter than that (frames were lost), or if SQLite
applied fewer bytes than the frames' last commit spans (a frame before it is damaged). These two catch lost or damaged
frames that held no event, such as a truncation's. The last commit is read from the frame headers alone: the end of the
last frame whose salts match the log's header and whose commit size is non-zero. Frames a rolled-back transaction left
after it carry commit size 0 and ask for nothing. A recorded figure that is neither 0 nor a log header plus whole frames,
or a two-field manifest with a field that is not a number, throws `InvalidDataException`. A one-field manifest that is
not a number reads as absent, as an earlier version read it. A manifest an earlier version wrote has
no `CommittedWalBytes`, so only its head is checked. A generation with no manifest restores without these checks.

## The sink port

`IDurableReplicationSink` handles opaque byte segments:

- **The base is streamed**: `PutBaseAsync(generation, Stream)` and `OpenBaseAsync(generation)`, which returns
  `Task<Stream?>` (ADR-0072). A full-size base has no 2 GB or large-object-heap limit on snapshot or restore.
- **Frame runs stay in memory**: `AppendFramesAsync(generation, ReadOnlyMemory<byte>)` and `ReadFramesAsync`. A run is
  bounded by the rotation threshold and captured under the write lock before it ships, so there is nothing unbounded
  to stream.
- `ListGenerationsAsync` lists generations in ascending order.
- The completeness watermark is optional: `PutManifestAsync` and `ReadManifestAsync` have default implementations
  (do nothing, and return `null`), so a sink that skips them restores without the check (ADR-0053).

| Sink | Where | Notes |
| --- | --- | --- |
| `FileSystemReplicationSink` | `Metatron.Sqlite` (ships) | One folder per generation, holding `base.db` (written to a temp name and renamed after a flush to disk; on Windows the rename is written through to disk; on POSIX the folder is synced, and a root the put creates is synced into its parent), the appended `frames.wal`, and a `manifest` watermark (the head, then the WAL bytes shipped, as decimal text); it can also hold a temp file a put cut off by a crash left. It refuses an unsafe generation id (path traversal or a separator). Its listing is empty only when the root folder does not exist; any other failure to read the root throws, so the pump's retry lists again. A cloud sink (Azure Blob, S3) follows it as the worked example. |
| in-memory double | the test project | A partner for the contract tests; fast, with no disk. It is not in `Metatron.Testing`, which depends only on the core and has no SQLite. |

## Configuration

Set `SqliteDatabaseOptions.ReplicationSink` to opt in, and `ReplicationCheckpointThresholdBytes` (default 4 MiB) to
size a generation's WAL. Replication **requires** `JournalMode = Wal`, a file-backed `DataSource` (not `:memory:`),
and an `IEventNotifier` on the store: the port, in any implementation that honors it (ADR-0068), because its
`Subscribe` wakes the pump. The store checks each of these when it is constructed and fails loudly.

The `DataSource` must also be a **plain path, not a SQLite `file:` URI** (ADR-0097): `SqliteConnectionFactory` throws
an `ArgumentException` for a URI when a `ReplicationSink` is set, before it opens any file. A store without a sink still
opens a URI.

The base snapshot and the `-wal` the pump reads are named after the file SQLite reports for the store's open writer
connection (`sqlite3_db_filename`), which is the name SQLite gives the `-wal` it writes. A `DataSource` that is a
symbolic link to the database file therefore replicates the file the link names.

## Verification status

- **Executed** (`DurableRestoreTests`, `ReplicationPumpResilienceTests`, `ReplicationLifecycleTests`, on Windows):
  - replicate, wipe the local disk, restore, and `VerifyIntegrity().IsValid` holds (50 events);
  - the same across forced checkpoint rotations (several generations);
  - a tampered frame is rejected, so the restore fails closed below the generation's head watermark (ADR-0053)
    without accepting corruption; an incomplete generation (a base short of its manifest head) fails closed with
    `IncompleteRestoreException`;
  - a scan of the durable copy finds **no plaintext payload**, only ciphertext;
  - an outside `wal_checkpoint(TRUNCATE)` during replication makes the pump **realign** (ADR-0042) rather than
    silently drop the frames written after it; the frozen mid-run image restores whole;
  - an append that races pump shutdown is rejected (`ReplicationDisposalRaceTests`, ADR-0043), so nothing commits
    after the final flush and the replica holds exactly the events from before the dispose;
  - a CsCheck property: restore keeps the exact event count, for any count;
  - a soak (`Category=Stress`): 8 writers × 500 appends under live replication, then a restore and verify of all
    4000 events.
- **Contract tests** (`ReplicationSinkContractTests`) run the same checks against the file-system sink and the
  in-memory double.
- **Across operating systems** (win-x64, linux-x64, osx-arm64): the replication acceptance tests, the property and
  the sink contract passed on Windows, on Debian x64 and on macOS arm64. Restore rebuilds and verifies the encrypted
  ledger the same way on every platform.
