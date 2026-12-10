# ADR-0130: every replication base follows a checkpoint that emptied the -wal

**Status:** Accepted
**Date:** 2026-12-10
**Supersedes in part:** [ADR-0127](0127-the-pump-ships-committed-frames-a-close-fences-writes-and-restore-passes-over-a-stale-base.md).
The Open item at lines 198-200, "a shred or another write that adds no event leaves the head unchanged. A restart
base whose checkpoint predates that write ties the floor and is chosen, so the write is lost; after a shred the old
key returns. Only a writer-side cure can see this", is closed for every archive a 0.63.1 pump writes. This ADR is that
writer-side cure. The rest of ADR-0127 stands, including the Open item at line 196 and the restore's floor.

## Context

ADR-0127 left one fault open on purpose (#69957). The restore passes over a generation whose base falls below the
highest head a manifest recorded. It compares heads, and a head is the highest event sequence. A write that adds no
event leaves the head where it was. These writes do that: a shred, `RewritePayload`, a partial `TruncateBelow`,
`RechainLog` and a snapshot delete.

The pump put a restart base from the `.db` as of its last checkpoint, and then shipped the `-wal`. A restart base copied
before such a write therefore held the old data. Its head equalled the floor, so it tied the floor, and the restore
chose it. The restore returned the old data, and after a shred the old key came back. Run on the base b5b838a7 (0.63.0),
the shipped shred was lost: the restored copy read 0 of 6 payloads shredded and 6 of 6 readable (result review, trial T1).

## Decision

1. **Every base follows a TRUNCATE checkpoint that reports busy 0.** `ShipBaseAsync` puts nothing unless the
   `PRAGMA wal_checkpoint(TRUNCATE)` it follows emptied the `-wal`. The pump does this for every road that puts a base:
   the first generation at open, a fault restart, a broken restart, the retry in a final flush, and a rotation. The
   rotation already ran this checkpoint and keeps it. The other roads now run it too. After such a base the `-wal` is
   empty, so each frame shipped after it is a commit made after the base, and none of them can take the restore below
   the base.
2. **The checkpoint runs under the write gate.** `CheckpointUnderGate` takes one hold of the write gate for the
   checkpoint. A write cannot land between the checkpoint and the base copy that pins the same state.
3. **The restart's checkpoint runs with `busy_timeout` 0.** `CheckpointTruncateWithoutWaiting` sets the wait to 0 for
   the checkpoint and sets the connection's own value back in a `finally`, inside the same gate hold. The gate is never
   held while the pump waits for a reader. The rotation's checkpoint keeps its wait.
4. **A busy restart puts no base and does not count against the fault budget.** A checkpoint that reports busy 1
   (another connection reads the database or runs its own checkpoint) throws `CheckpointKeptLogInPlace`, a
   `StoreBusyException`. The pump retries after the backoff. This does not count as a failed attempt unless the store
   is closing (`TakeUncountedRefusal`). A reader therefore stalls replication with the lag visible, and the pump
   catches up when the reader ends.
5. **The failed-attempt count runs across passes.** `_failedShipAttempts` counts each failure and faults the pump at
   `MaxShipAttempts`, which is 6. It resets after a manifest put (in `ShipFramesAsync`) and once after the startup
   pass returns, so failures at open do not count against later frames. A sink that refuses frames or manifests
   faults the pump after six failed passes.
6. **The fault message names two causes.** When the checkpoint cannot empty the `-wal`, the message says no base was
   put, because another connection was reading the database or running its own checkpoint, and says what to do for
   each. It does not name `BusyTimeoutMs`, because this checkpoint does not wait.
7. **The base snapshot stays pinned until the generation's first frames ship.** The read transaction that pins the
   base's snapshot stays open after the copy, until the sink acknowledges the generation's first frames. While it is
   open, no checkpoint, the pump's or another connection's, can copy later frames into the `.db` or reset the `-wal`,
   so every write after the base stays in the `-wal` until it ships. The pump releases the snapshot before its own
   restart and rotation checkpoints and when it stops. Without it, an outside `TRUNCATE` between the base and the first
   capture emptied the `-wal`: the pump read that as nothing new, called an unshipped append durable, and left a shred
   out of the archive (PR #211 review, finding 1, and its shred variant, both reproduced).
8. **Nothing else changes.** The manifest format, the sink port (`IDurableReplicationSink`) and `ReplicaRestore` are
   unchanged. No public member changes.

## Why

A restore must never come back below a write the pump reported durable. The old restart base broke that for any write
that adds no event. The only state that cannot hold such a write is an empty `-wal` over a fully checkpointed `.db`:
the base then holds every committed write, and every later frame is newer than it. Busy 0 is the one answer that says
so.

Proof: R01 (a shred) and R02 (`RewritePayload`) fail on the base and pass here. R03 (a busy checkpoint puts no base
and does not fault), R04, R05, R06 and R08 (the attempt budget across passes and the reset at start) and R07 (a reader
on the newest snapshot puts no base) pass on Windows and macOS. R09 (an outside checkpoint empties the `-wal` of an
append before the first capture) and R10 (the same for a shred) check that the archive holds the write. The held proofs H1 (the shipped shred on the first
generation at open) and H2 (a partial `TruncateBelow` at head 9, on a restart) are red on the base and green here. The
shred road, `RewritePayload` and a partial `TruncateBelow` have facts of their own. `RechainLog` and a snapshot delete
reach the same road, `ShipBaseAsync`, and have no fact of their own.

## Rejected

- **Restarting when the head moved past the base's head with nothing shipped.** It caught a lost append and missed a
  lost shred, which adds no event. It was built (6f8888de) and replaced by decision 7.
- **`PRAGMA data_version`.** The pump checkpoints on the store's own writer connection, which also makes the shreds
  and appends, so that counter does not move for them, and an outside checkpoint is not a commit.

- **A checkpoint that is complete but not truncated** (busy 1 with every frame folded into the `.db`). The outside
  read showed that it lets a partial upload of the first frames lay frames that predate the shred over the base. This
  was the first build; it was withdrawn and replaced by decision 1.
- **Frames that start past the frames the base folded.** Each frame's checksum chains from the `-wal` header and the
  frames before it, so a frame cannot start in the middle of a chain.
- **A new manifest field.** It is a format break for readers of 0.60.0 to 0.63.0.
- **Shipping frames before the base.** It breaks the sink port's order, base before frames.
- **A restore that passes over a base that has no frames.** No fact tells a stale base from a complete one.

## Consequences

- **Another connection's checkpoint waits for the first frames.** From a base put until the sink acknowledges the
  generation's first frames, a checkpoint by another connection cannot pass the base's snapshot, and the `-wal` grows
  in that time. A sink that refuses those frames holds it until the pump faults or stops.

- **Residual:** an archive that a 0.63.0 or older pump wrote can still end in a stale base-only generation. The
  restore may choose it and return the old data. The cure is a fresh generation after the upgrade: the first
  generation a 0.63.1 pump puts at open is checkpointed, so one open with 0.63.1 makes the newest generation safe.
  Until then such an archive keeps the old fault.
- **A reader can stall replication.** While a local connection holds the checkpoint (it reads, or it runs its own
  checkpoint), the restart puts no base. The lag shows in the replication status, no fault is raised, and the pump
  catches up after the reader ends.
- **A close with such a reader can fault.** While the store is closing, a refused restart counts against the budget,
  so a close cannot wait without bound. Measured: the close took 4.5 s and the pump was faulted (result review,
  trial T3). The base build waited 32.7 s on the rotation's checkpoint wait.
- **The archive then lacks the last events** until the next open, which ships them. The local file keeps them, and the
  status reports the fault.
- **Cost:** a restart now holds the write gate for the checkpoint itself and no longer for a wait.
- **Closed:** the second Open item of ADR-0127 (lines 198-200). The first Open item (line 196), the no-manifest sink
  item and the rest stay open as ADR-0127 states them.
- **Versioning:** no public signature changes, so this is a patch, 0.63.1, all four packages in lockstep.
