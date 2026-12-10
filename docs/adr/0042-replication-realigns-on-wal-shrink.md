# ADR-0042 - Metatron: the replication pump realigns on an external WAL shrink (extends ADR-0029)

**Status:** Accepted · **Superseded in part by [ADR-0127](0127-the-pump-ships-committed-frames-a-close-fences-writes-and-restore-passes-over-a-stale-base.md)** (a broken tail, from a shorter `-wal` or a changed log header, restarts the generation in place of the length compare)
**Date:** 2026-06-17
**Extends:** ADR-0029 (durable physical WAL replication) and ADR-0030 (replication health surface). Does not
supersede them - it closes a silent-loss gap in the pump's offset accounting. Release-hardening cross-model
audit finding **M-22**.

## Context
The replication pump (ADR-0029) ships the store's physical `-wal` bytes to a sink, tracking how far it has
shipped with a byte cursor, `_shippedWalOffset`. With `wal_autocheckpoint=0` the pump is normally the ONLY
thing that checkpoints (and resets) the `-wal`, so the cursor stays valid: each ship reads `[offset .. end]`
and advances.

M-22: if **anything other than the pump** checkpoints the WAL - an out-of-band operator handle, a mis-wired
second connection, any external `PRAGMA wal_checkpoint(TRUNCATE)` - the `-wal` is truncated back toward empty.
Frames written *after* that checkpoint then occupy a LOWER file offset than `_shippedWalOffset`. The pump's
next offset-relative read sees `file-length <= offset`, returns an empty tail, treats it as "nothing new", and
advances `DurableSequence` to the current head anyway. The post-checkpoint frames are **silently skipped** -
absent from the replica - while the health surface reports them durable. A crash before the next clean
rotation loses them for good.

`Reclaim()`'s VACUUM + checkpoint is already barred while replicating (M-21 / ADR-0029), but that is only one
source of an external checkpoint; the pump must defend against any other.

## Decision
The pump **detects WAL shrinkage under the write gate and realigns by restarting the generation**, instead of
trusting an offset cursor that now points past the end of a truncated file.

1. The two gated capture primitives (`ReadWalTailUnderGate`, `CaptureRotationUnderGate`) now also return the
   **current `-wal` length**, read in the same gate hold as the tail and the head sequence.
2. Before trusting an (empty) tail, the pump compares: `walLength < _shippedWalOffset` means an external
   checkpoint shrank the file below the cursor. (A clean *equality* after the pump's OWN rotation truncation is
   not a shrink - only a length **strictly below** the offset means indexed bytes have vanished.)
3. On a detected shrink the pump calls the existing `RestartGenerationAsync()` - a fresh base snapshot + the
   full current `-wal` from offset 0 - so no post-checkpoint frame is skipped. This reuses the same generation
   restart primitive added for M-20 fault recovery; the byte cursor cannot be resumed across a checkpoint, so a
   realign (not a resume) is the only correct response.
4. Both the plain ship path and the rotation path realign identically.

## Honest scope
- This defends the replica's **completeness** against an external checkpoint. It does not make an external
  checkpoint *good practice* - the supported posture is still "let the pump own checkpointing" (`Reclaim` stays
  barred while replicating). It makes an out-of-band checkpoint *non-destructive* rather than silently lossy.
- A realign re-ships a fresh base snapshot, so a flurry of external checkpoints costs base-snapshot bandwidth.
  That is the correct trade for never losing a frame; external checkpoints are not expected on the hot path.

## Executable proof
`tests/Metatron.Tests/DurableReplicationTests.cs`:
- `An_external_checkpoint_that_shrinks_the_wal_makes_the_pump_realign_instead_of_losing_frames` - replicate a
  first batch, wait for it to ship, force an external `wal_checkpoint(TRUNCATE)` on a SEPARATE connection,
  append a second batch, then **freeze the durable image mid-flight** (before dispose, whose clean checkpoint
  base would mask the loss) and restore from that frozen image. Post-fix all events restore with a valid chain;
  pre-fix the restore is SHORT by exactly the post-checkpoint batch (40 of 80 survive), proving the silent drop
  and the fix. The existing `DurableReplicationTests` / `ReplicationHealthTests` guardrails stay green.

## Consequences
- (+) An external checkpoint can no longer silently truncate the replica; `DurableSequence` stops overstating.
- (+) No new public API and no on-disk format change - purely an internal accounting fix; the public-API
  goldens are unchanged.
- (−) An external checkpoint now triggers a base-snapshot re-ship (a realign), trading bandwidth for
  correctness - acceptable because external checkpoints are off the supported hot path.

**Versioning:** internal-only change (no public surface). Ships in the next release-hardening patch bump.
