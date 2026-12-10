# ADR-0053 - Metatron: per-generation restore head watermark (fail-closed on an incomplete restore)

**Status:** Accepted · **Superseded in part by [ADR-0126](0126-a-restore-stages-checks-and-folds-the-generation-then-publishes-it-by-one-rename.md)** (restore checks a staged copy before it writes the target's name, and the manifest also records the write-ahead log bytes shipped) · **Superseded in part by [ADR-0127](0127-the-pump-ships-committed-frames-a-close-fences-writes-and-restore-passes-over-a-stale-base.md)** (a generation with no manifest is held to the head the nearest older manifest records)
**Date:** 2026-06-18
**Builds on:** ADR-0029 (durable physical replication - generations of base + WAL frames, the restore path),
ADR-0017 (tamper-evident chain) + ADR-0025 (head anchor - the integrity oracle a restore is validated against),
ADR-0030 (durable-sequence lag surface - the head the pump tracks).
**Amends:** ADR-0029 §restore - that decision deferred detecting "restored to an older COMPLETE state" to a
future per-generation watermark; this ADR adds it. ADR-0029's at-rest format and shipping protocol are
otherwise unchanged.

## Context
ADR-0029 replicates the store's physical bytes as **generations** (a base snapshot of the `.db` plus the run
of WAL frame bytes after it) and restores from the newest generation that has a base. The restore writes the
base as the `.db` and the frames as the `-wal`, crash-atomically (each staged fsync'd + atomically renamed),
then the consumer reopens and calls `VerifyIntegrity()`.

That leaves one gap ADR-0029 explicitly deferred (cross-model audit **M-19 / N-10**): a restore that applies a
base but **not** its frames - frames lost in transit, a partial sink, a base-only generation - comes up at an
**older but internally-consistent** state. The base is a valid checkpoint, the chain over it verifies, the head
anchor matches *that* head - so `VerifyIntegrity()` **blesses it**. The consumer believes they restored to head
N and silently got head M < N. `VerifyIntegrity` cannot catch this: it proves the restored bytes are
*self-consistent*, not that they are *complete* relative to what was replicated.

The missing fact is **how far the generation was supposed to reach.** Nothing in the ADR-0029 format records it.

## Decision
Record a per-generation **completeness watermark** in the replication format and fail the restore closed when
the reconstructed database opens below it.

- **`ReplicationManifest { long HeadSequence }`** - the highest event sequence a COMPLETE restore of a
  generation must reach (its base + all its frames applied). Seq-only by deliberate scope: a *shorter*
  reconstruction is the M-19 threat, and a head-sequence comparison catches it; binding the head *chain hash*
  as well (to also catch a same-sequence divergent tail) is a future hardening, not needed for M-19 and kept
  out to keep this change additive and low-risk.
- **`IDurableReplicationSink.PutManifestAsync` / `ReadManifestAsync`** - added as **default-implemented**
  interface members (a default no-op write / `null` read), so existing custom sinks compile and run unchanged.
  A sink that does not persist the manifest simply forfeits the guard (restore proceeds **unguarded**, the
  legacy behavior) - distinct from a manifest that is *present* and shows the restored head fell short.
- **The pump writes the manifest** after a generation's frames are durable, recording the head those frames
  reach (`ShipPendingAsync` / `RotateAsync`). **Frame-bearing generations only** - a base-only generation is
  self-complete (its base already contains its head), so it needs no manifest and an absent one correctly
  restores unguarded. A manifest may briefly lead the frames it describes; that is the **safe direction** (a
  manifest ahead of the bytes makes restore fail closed, never falsely pass).
- **`RestoreFromArchiveAsync` fails closed** (inside the method, not opt-in): after writing the files it reads
  the generation's manifest; if present, it opens the reconstructed database and compares the opened head
  (`MAX(sequence)`, or 0 when the events table is absent - an all-frames-rejected restore) to
  `manifest.HeadSequence`. A short head throws **`IncompleteRestoreException`** with an actionable message
  rather than returning a silently older state. A null manifest → proceed unguarded.

The `FileSystemReplicationSink` persists the manifest as a `manifest` sidecar in the generation directory,
fsync'd + atomically renamed + directory-entry-synced (ADR-0053 composes with the B-06 directory fsync).

## What this enables, and the honest limits
- **Enables** detecting an incomplete/stale restore (base-only, lost frames, a truncated tampered generation)
  that is physically consistent and would otherwise pass `VerifyIntegrity` - the M-19 gap, closed.
- **Interaction with tamper-truncation (ADR-0029):** a tampered frame is rejected by SQLite's per-frame
  checksum, truncating the generation; that truncation now also falls below the manifest, so a tampered
  generation **fails closed** rather than silently admitting the valid-but-shorter prefix as if complete. Both
  guarantees hold: no corrupt data is admitted AND the short result is refused.
- **Limit - seq-only:** a tampered tail that reproduces the SAME head sequence with different content is not
  caught by the watermark (it is caught by the chain itself / `VerifyIntegrity` for content). Binding the head
  chain hash is the noted future hardening.
- **Limit - opt-in per sink:** a custom sink that does not implement the manifest methods restores unguarded
  (the legacy behavior), by design - the guard is additive, not a breaking requirement.

## Consequences
- (+) M-19 closed: an incomplete restore fails closed with `IncompleteRestoreException`, not a silent older state.
- (+) Non-breaking: the port grows two **default-implemented** methods; existing custom sinks are unaffected.
- (+) Composes with B-06 (the manifest sidecar is directory-fsync durable) and reuses the existing head read.
- (−) New public surface: `ReplicationManifest`, `IncompleteRestoreException`, two `IDurableReplicationSink`
  methods. Additive; the public-API golden is re-baselined.
- (−) `RestoreFromArchiveAsync` now opens the reconstructed database once (read-only) to read its head when a
  manifest is present - a small, bounded cost on the (rare) restore path, off the append hot path.

**Versioning:** additive public API + a new at-rest sidecar a fresh sink writes. Minor bump on landing (0.x) -
shipped in 0.28.0.
