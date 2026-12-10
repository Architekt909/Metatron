# ADR-0072 - Metatron: streamed raw-`.db` base snapshot (read-transaction-pinned, chunked)

**Status:** Accepted
**Superseded in part by [ADR-0097](0097-the-replication-base-reads-through-sqlites-own-file-layer.md) (2026-09-28):** how the raw `.db` bytes are read.
**Date:** 2026-06-18
**Supersedes:** ADR-0059 (streamed replication base snapshot - SQLite Online Backup API).
**Builds on:** ADR-0029 (durable physical replication), ADR-0030 (replication health), ADR-0063 (ChaCha20
cipher pin). Round 2 finding **B-09**.

## Context
ADR-0059 named the real defects in the replication base snapshot (`SnapshotDatabaseUnderGate` reads the whole
`.db` into one `byte[]` **while the write gate is held**: a ~2 GB / Large-Object-Heap ceiling, appends frozen
for the whole copy, and torn-base risk) and prescribed the **SQLite Online Backup API** as the fix. On
implementation, that mechanism was found **incompatible with this design** - verified two ways:

1. **It does not avoid the freeze with the pinned library.** Microsoft.Data.Sqlite 10.0.8's `BackupDatabase`
   "backs up as quickly as possible and **blocks other connections from writing**," all-at-once with no
   incremental lock-release (MS Learn, *Online backup*). The "no full-duration freeze" benefit ADR-0059
   claimed is not delivered.
2. **It breaks encrypted restore.** Replication is **physical** (ADR-0029): the pump ships the source's own
   `-wal` ciphertext frames verbatim. The pinned **ChaCha20** cipher (ADR-0063) derives the page key via
   PBKDF2-SHA256 from a **random per-database salt stored in the first 16 bytes of the file**
   (SQLite3MultipleCiphers docs). The Online Backup API writes a **new** database, so it mints a **fresh**
   salt → a different key. A base whose salt differs from the frames shipped after it cannot decrypt on
   restore.
   - **MEASURED** (spike, 2026-06-18): a backup base of a 30-event encrypted store + the source's 708 KB of
     physical `-wal` frames → source `.db` salt `2AE79F93…`, backup `.db` salt `BF811D66…` (different); the
     restore wrote the files but the reopen failed `SQLITE_NOTADB` ("the configured Password is wrong for
     this encrypted database"). The spike was removed after confirming - this ADR is its lasting record.

## Decision
**Stream the raw `.db` bytes** (preserving the source's salt) chunked to the sink, **off the write gate**,
under a **SQLite read-transaction snapshot**:

- The base is the raw `.db` main-file bytes - the same salt as the live database whose `-wal` frames are
  shipped after it, so base and frames share the one decryption key.
- The read runs **off the write gate**: in WAL mode appends touch only the `-wal`, and the pump is the sole,
  serial checkpointer (the store opens `wal_autocheckpoint=0` when a sink is configured), so the `.db`
  main file is stable while appends keep flowing - no freeze.
- A **read transaction pins a consistent WAL snapshot for the FULL duration of the read** (never released
  between chunks); under Metatron's single-checkpointer model no checkpoint can advance/truncate and tear
  the base. A rogue external checkpointer is out-of-contract and is superseded by the existing WAL-shrink
  realign (ADR-0042 / M-22).
- The base is **chunked** to the sink (no single whole-file array) → no ~2 GB / LOH ceiling, on the snapshot
  AND on restore. The `IDurableReplicationSink` base methods become stream-shaped (`PutBaseAsync(Stream)` /
  `OpenBaseAsync(): Task<Stream?>`); frame methods stay `ReadOnlyMemory<byte>`/`byte[]` (a frame run is
  bounded by `ReplicationCheckpointThresholdBytes` and must be captured under the gate anyway).
- The Exclusive-locking single-connection profile (ADR-0028) cannot open a second connection, so it reads
  the raw `.db` under the gated writer connection (on-gate) - keeping the no-LOH and no-torn wins; only that
  opted-in mode forfeits the no-freeze win.

**Do NOT re-propose the Online Backup API** (or any "logical / cleaner copy" of the database) for the base:
it re-salts the file and silently breaks physical-WAL composition. This rejection is recorded here so it is
not relitigated.

### Load-bearing invariant (do not erode)
> **Physical WAL replication requires the base to preserve the SOURCE's KDF salt, so the base and the frames
> shipped after it share the one page-decryption key.** Any base produced by a copy that re-encrypts the
> database (a new file ⇒ a new ChaCha20 salt) cannot decrypt the source's physical `-wal` frames on restore.

## Consequences
- (+) No ~2 GB / LOH ceiling (base streamed chunked on snapshot and restore); appends are not frozen for the
  copy; the base is consistent (read-tx-pinned), not torn.
- (+) Encryption + physical composition preserved byte-for-byte - the ADR-0029 "replicate the bytes"
  invariant holds for real-sized encrypted databases.
- (−) Sink base port changes shape (`Stream` rather than `byte[]`); a behavioral/API delta - minor bump on
  landing.
- (−) **WAL bloat during the snapshot:** while the base read is in flight the read transaction pins the WAL,
  so the `-wal` keeps growing with ongoing appends and **cannot fully checkpoint until the read closes**. It
  self-corrects once the snapshot completes, but on a very large database under a high append rate this is
  real, temporary `-wal` growth for the duration of the copy. Accepted as the cost of a non-blocking,
  consistent, salt-preserving base.
- (=) Replicate-the-bytes-not-the-events invariant (ADR-0029) is preserved.

**Versioning:** sink port + behavior change → minor bump on landing; the signature delta noted in the
chronicle.
