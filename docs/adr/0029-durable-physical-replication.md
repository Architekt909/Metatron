# ADR-0029 - Metatron: durable physical replication of the encrypted store + restore-on-boot

**Status:** Accepted · **Superseded in part by [ADR-0126](0126-a-restore-stages-checks-and-folds-the-generation-then-publishes-it-by-one-rename.md)** (restore folds the frames into one file and publishes it by one rename; the restored database has no `-wal`) · **Superseded in part by [ADR-0127](0127-the-pump-ships-committed-frames-a-close-fences-writes-and-restore-passes-over-a-stale-base.md)** (the pump reads the log header's salts and ships only committed frames of one log run; a changed header starts a new generation)
**Date:** 2026-06-16
**Builds on:** ADR-0007 (the SQLite substrate / WAL lifecycle), ADR-0012 (the connection model), ADR-0015
(the in-process `EventNotifier`), ADR-0017 (the tamper-evident chain hashed over STORED bytes), ADR-0018
(encryption), ADR-0026 (verify-without-reading). The **headline** of the cloud/ephemeral-durability set
(ADR-0028 journaling, **0029 this**, ADR-0030 replication health, ADR-0031 delegate keys).

## Context
Ephemeral cloud compute (the driving case: [internal project] on Azure Linux App Service) gives you a **fast local
container disk that is wiped on every restart**, and a **persistent network share where WAL is unsafe**
(ADR-0028). A system of record cannot live on either alone: local disk loses everything on a restart, and the
share can't run the fast journal. The need is to **continuously replicate the store to durable storage and
restore it on boot** - without weakening either guarantee that makes Metatron worth using: encryption at rest,
and the tamper-evident chain.

## Decision
1. **Replicate PHYSICAL bytes, never the logical event stream.** The chain hashes the *as-stored ciphertext*
   (ADR-0017) and payloads are encrypted (ADR-0018), so shipping the physical file/WAL bytes preserves
   encryption **and** the chain **byte-for-byte**, and never exposes plaintext. A logical ship-and-replay would
   (a) **re-chain on restore**, destroying tamper-evidence, and (b) decode **plaintext** into the durable store.
   Logical replication is therefore **forbidden**; this is the load-bearing correctness constraint.
2. **Engine: WAL-frame shipping (Litestream-faithful).** Continuously ship the physical `-wal` frames
   (page-image deltas - each `24 + page_size` bytes, frame-aligned; verified layout in the replication spec)
   since the last durable offset, plus a **base snapshot per generation**. Metatron **owns checkpointing**
   (`wal_autocheckpoint=0` → ship frames → `PRAGMA wal_checkpoint(TRUNCATE)` → rotate a new generation when the
   WAL header's salt-1 increments). Restore = base snapshot + ordered frames → the exact file. The public
   guarantee is identical to a simpler whole-file snapshot model, so frame-deltas are an internal choice, not a
   lock-in.
3. **`IDurableReplicationSink` ships OPAQUE physical byte segments** (a base, and frame ranges) - **not**
   `EventEnvelope`s, which would *be* logical replication. Because it deals in SQLite physical bytes it is a
   **substrate concern and lives in `Metatron.Sqlite`**, keeping the pure core free of I/O and bytes (the
   architecture tests stay green). A **filesystem reference sink** ships; an **Azure Blob example** is documented
   in the sample/ADR (the cloud sink stays a consumer responsibility). An **in-memory sink double** lives in
   `Metatron.Testing` for the cross-implementation contract.
4. **A background pump subscribes via `EventNotifier`** (ADR-0015). On each notification it reads the new `-wal`
   bytes (frame-aligned) since the last shipped offset and ships them. **Local append stays
   synchronously durable**; replication is asynchronous, so durable lag is real and is surfaced separately
   (ADR-0030, replication health).
5. **`RestoreFromArchive` boot path:** rebuild the local `.db` from the base + ordered frames, open it, and run
   **`VerifyIntegrity()` FAIL-CLOSED** - a typed, actionable error on a broken chain or a tampered frame; it
   never silently starts empty.

## Invariants / consequences kept by the tests (EXECUTED, not asserted)
- **`restore(replicate(x))` is byte-identical and `VerifyIntegrity().IsValid`** - run for real on
  win-x64 / linux-x64 / osx-arm64 via `xplat-run` (kill the process + wipe local disk + restart ⇒ restored).
- **A tampered durable frame is detected on restore** - adversarial fuzz flips/truncates/splices frames at every
  position ⇒ a typed fail-closed error, never wrong-but-plausible data.
- **The durable store contains ciphertext only** - it is scanned for plaintext payloads and contains none.
- **The pure core stays free of replication** (NetArchTest) - sink, pump, and restore live in the adapter; no
  bytes/I/O leak into `Metatron`, and the sink ports carry no domain type.
- **Local append latency is unchanged** - replication is off the append path; benchmarked against plain append.
