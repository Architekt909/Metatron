# ADR-0127: the pump ships committed frames of one log run, a close fences writes and keeps its status, and restore passes over a stale base

**Status:** Accepted
**Date:** 2026-12-10
**Supersedes in part:** [ADR-0029](0029-durable-physical-replication.md), decision 2 at lines 26-28: "since the last
durable offset ... rotate a new generation when the WAL header's salt-1 increments". Up to 0.60.0 the pump read no
salt: it shipped the `-wal` from its offset to the file's end. It now reads the log header's salts, ships only the
committed frames that carry them, and starts a new generation when the header's salts change (decision 3). The rest
of ADR-0029 stands.
[ADR-0030](0030-replication-health.md), lines 32-33: "reading it never blocks or perturbs appends". A replicating
store with Exclusive locking serves its reads on the writer connection (`SqliteEventStore.cs:218`), so the live
status read takes the write gate (`SqliteEventStore.Gates.cs:104-105`) and waits behind a write or a pump capture.
(An in-memory store cannot replicate, `SqliteEventStore.cs:300`.) Lines 34-35 gain decision 2: the status keeps
answering after a close. Lines 30-31, `DurableSequence ≤ LastSequence`, stand, with one open item below. The rest of
ADR-0030 stands.
[ADR-0042](0042-replication-realigns-on-wal-shrink.md), lines 30-34: the two captures return the `-wal` length, and
the pump restarts on `walLength < _shippedWalOffset`. The captures now return a tail that says whether it is broken,
and a shorter `-wal` is one of three ways a tail breaks (decision 3). The restart itself (lines 35-39) stands.
[ADR-0043](0043-no-append-past-the-final-replication-flush.md), its decision at lines 20-30, which fences appends:
the fence now also covers writes through `ExecuteWrite` (decision 1). Lines 35-36, "nothing the local store accepted
is left unreplicated at dispose": three projection writes still commit while the close drains the notifier, and the
replica does not hold one that commits after the final capture (decision 1). Line 39, "An append racing dispose now gets `ObjectDisposedException`": a
maintenance, key or snapshot-delete write racing a close now gets it too. The rest of ADR-0043 stands.
[ADR-0053](0053-replication-restore-head-watermark.md), lines 41-43: "a base-only generation is self-complete (its
base already contains its head), so it needs no manifest and an absent one correctly restores unguarded". A restarted
generation's base is the `.db` as of the last checkpoint, and the frames that complete it ship after it. A generation
with no manifest is now held to the head the nearest older manifest records (decision 6). Lines 46-48, the opened head
`MAX(sequence)` compared with `manifest.HeadSequence`: the comparison now reads the staged copy's `AUTOINCREMENT`
high-water mark (decision 6). The rest of ADR-0053 stands, the opt-in per sink at lines 64-65 included.
[ADR-0126](0126-a-restore-stages-checks-and-folds-the-generation-then-publishes-it-by-one-rename.md), lines 74-76:
"The newest-first walk passes over a generation only when the sink returns no base". It also passes over a generation
with no manifest whose staged copy falls below the floor (decision 6). Lines 196-197, the Open item "without a
manifest it is published": such a generation is published only when its staged copy reaches the floor. It still gets
no frame check. Line 87, "rolled-back frames included", and line 169, "The pump's offset runs to the `-wal`'s physical
end": a manifest this version writes counts only committed frames of one log run (decision 4). Archives an earlier
pump wrote can still hold rolled-back frames, so the restore's frame-header scan stays. Lines 177-178 ("Rejected
here") and the Open item at lines 201-202 are taken up by decision 4. The rest of ADR-0126 stands.

## Context

The round 5 cross-model review and two later reviews found six faults in the replication pump, the close and the
restore, all at 0.60.0 (origin/main c2daa40c).

- **A failed final flush was silent (#49729, R5-006).** `GetReplicationStatus` read `LastSequence` live
  (`SqliteEventStore.Replication.cs:26` at c2daa40c), which throws `ObjectDisposedException` once the store is closed
  (`SqliteEventStore.Reads.cs:21`). So after `Dispose` a host had no way to learn that the last frames never reached
  the sink.
- **A WAL reset hid unshipped frames (#49748, R5-027).** A reader that holds the `-wal` makes the rotation's
  `TRUNCATE` busy. Once it lets go, SQLite starts the `-wal` again from its first frame at the same length, with new
  salts. The pump compared only lengths (`:237` at c2daa40c), saw nothing new (`Replication.cs:144`), and moved the
  durable position to the head (`WalReplicationPump.cs:224`). The result review measured it with the next base put
  parked: durable 11, and a copy of the sink restored 10.
- **Writes raced the close (#49749, R5-028).** Only the append paths and `RewritePayloads` checked `_closing`.
  `ExecuteWrite` checked `_disposed` alone (`SqliteEventStore.Gates.cs:37` at c2daa40c). A shred, a revocation, a
  payload rewrite, a re-chain, a truncation or a snapshot delete could commit after the final flush, so a restore
  brought back what the caller was told was erased.
- **A rolled-back spill hid later commits (#66210).** A transaction that spills into the `-wal` and rolls back leaves
  frames past the last commit. The pump's offset ran to the file's end (`Replication.cs:148` at c2daa40c). The next
  commit wrote below that offset at the same length, so it never shipped, yet the durable position moved. Batch 3's
  result review measured durable 9 and a restore of 6.
- **Restore chose a stale restarted base (#66861, PR #204 F16).** A restarted generation puts the `.db` as of its
  last checkpoint as its base, then ships the `-wal` that completes it. A failure between the two leaves a base-only
  generation, and restore took the newest generation with a base (`ReplicaRestore.cs:66` at c2daa40c), below what was
  already reported durable.
- **A failed first listing reused generation 1 (#68900).** When the sink's first `ListGenerationsAsync` failed
  (`WalReplicationPump.cs:175` at c2daa40c), the retry's `RestartGenerationAsync` incremented a counter still at 0
  (`:163`). It replaced generation 1's base and appended to its frames. The result review measured, at the base, a
  status of 6 durable and a silent restore of 3.

## Decision

1. **A close fences writes, except three projection writes.** `ExecuteOnWriterConnection(work, refuseOnceClosing)`
   (`SqliteEventStore.Gates.cs:39`) holds the one check, inside the write gate and before `work`: with
   `refuseOnceClosing` true it calls `ThrowIfClosingOrDisposed`, else it checks `_disposed` alone (`:47-50`).
   `ExecuteWrite` passes true (`:24`), so `RewritePayload`, `RechainLog`, `TruncateBelow`, `RewritePayloads`,
   `ShredStreamKey`, `ShredKeyScope`, `RevokeScopeKey`, `RevokeKeyScope` and `SqliteSnapshotStore.Delete` throw
   `ObjectDisposedException` once a close began, before a tombstone, a cache poison or a provider revocation runs.
   `Reclaim` does too on a store without a sink; a replicating store refuses it earlier, as before
   (`SqliteMaintenance.cs:633`). `RewriteWindow`'s own check is deleted; the door's check covers it. Three callers
   are exempt through `ExecuteProjectionWrite` (`:30-34`): `SqliteCheckpointStore.SetPosition` (`SqliteCheckpointStore.cs:49`),
   `SqliteTransactionalProjectionPump.RunToHead`'s page commit (`SqliteTransactionalProjectionPump.cs:92`) and
   `SqliteSnapshotStore.Save` (`SqliteSnapshotStore.cs:33`). A notifier callback can run them while the close drains
   it (ADR-0049). One that commits before the pump's final capture reaches the replica; one that commits after it
   does not. The pump's two gated reads
   and the serialized read path pass false (`SqliteEventStore.Replication.cs:146-152`, `:160-167`;
   `SqliteEventStore.Gates.cs:105`), so the final flush still runs.
2. **The status after close reports a recorded head.** `TryBeginClose` reads the head in the same gate hold, before
   it sets `_closing`, on a replicating store only (`SqliteEventStore.Disposal.cs:67-79`). A `SqliteException` from
   that read is kept in `_headAtClose`, not thrown, so the close goes on (`:73-76`). The pump writes
   `LastCapturedHead` at each capture before it writes a durable position from it (`WalReplicationPump.cs:233`,
   `:274`). Each pump capture after the close began replaces the head in `_headAtClose` with its own, under the write
   gate (`ReadCaptureHead`, `SqliteEventStore.Replication.cs:158-164`). Once `_headAtClose` is set,
   `GetReplicationStatus` reads fields only: `LastSequence` is the head of the latest reading since the close began,
   so after a healthy final flush it is the head that flush made durable, even when a truncation by another store
   lowered the head after the close began. When the read at close failed and no capture has run since, it is
   `LastCapturedHead` (`:53-69`). It reads the durable
   position first (`:27`). A failed head read at close sets `IsFaulted`. `FaultMessage` then ends with "The head
   sequence could not be read when the store closed (...), so LastSequence is the last head the replication pump
   read and may be below the head of the file.", after the pump's own fault message when both failed (`:30-44`). A
   store without a sink still returns `null` (`:22-23`).
3. **WalTail reads one handle and stops at the first salt mismatch and at the last commit frame.** `WalTail.Read`
   (`WalTail.cs:37`) opens the `-wal` once with `FileShare.ReadWrite` (`:44`) and reads through `RandomAccess`
   (ADR-0071). It reads the 32-byte header, then 24-byte frame headers from the cursor on. It stops at the first
   frame that runs past the file's end or whose salts differ from the header's (`:79-87`). The tail ends after the
   last commit frame before that stop (`:88-89`), so a rolled-back spill (commit size 0) is not part of it. The tail
   is broken when the file is shorter than the cursor, when a generation that shipped frames finds a header SQLite
   would not read, when the header's salts differ from those the cursor is bound to, or when a read ends inside the
   length the handle reported first: the file shrank under the read, so an empty tail would tell the pump "nothing
   new" over frames it never shipped.
   A broken tail restarts the generation: a fresh base, then the `-wal` from its start
   (`WalReplicationPump.cs:240-244`, `:279-283`). The format has one home: `WalCommitScan.ReadHeaderPageSize`,
   `HeaderSalts`, `SaltsMatch` and `IsCommit` (`WalCommitScan.cs:65`, `:80`, `:84`, `:89`), which the restore's
   `LastCommitEnd` reads too. Each capture reads the head first, then the tail, in one gate hold
   (`SqliteEventStore.Replication.cs:146-152`, `:160-167`), so a commit by another store between the two reads only
   adds bytes past that head.
4. **The shipped offset moves only by committed bytes the sink acknowledged.** `Advance` (`WalReplicationPump.cs:323-327`)
   is the one writer that moves the offset up. It runs after `AppendFramesAsync` returned (`:248-249`, `:287-288`),
   adds the tail's length, and binds the generation to the salts of its first shipped bytes. `StartCursor`
   (`:330-335`) clears the offset, the salts and the recorded head. So a generation's frames file is the WAL header
   plus committed frames of one salt pair, and its length is the offset, which the manifest records as
   `CommittedWalBytes` (`:254-255`, `:292-294`).
5. **RecordHeadAsync runs before both durable writes on a generation that shipped frames.** Before
   `ShipPendingAsync` moves the durable position (`:260-261`) and before the blocked rotation does (`:303-304`),
   `RecordHeadAsync` (`:342-352`) puts a manifest with the head when that head is above the head the generation's
   latest manifest records. A commit by another store between a capture's head read and its tail read ships under the
   earlier head, and a later pass with no new bytes moves the durable position to it; the manifest records that head
   first. A failed put throws to the retry, and the durable position does not move. The full rotation's durable write
   (`:315`) follows the new base's acknowledgement and needs none.
6. **Restore passes over a stale generation, and never publishes below a proven floor.** The walk goes newest first
   and carries `provenFloor`, the highest head a manifest read so far records: the manifest of every newer generation
   it passed, whether that generation's base was missing or it was passed over (`ReplicaRestore.cs:67-95`). A head a
   manifest records was durable. A candidate's floor is `provenFloor`, and for a candidate with no manifest also the
   `HeadSequence` of the nearest older generation that has a manifest (`NearestOlderManifestHeadAsync`, `:247-259`).
   Both are read before anything is staged (`:84-87`). After the staged copy opens, a copy whose `AUTOINCREMENT`
   high-water mark is below its floor is passed over (`:215-217`): the `finally` removes the stage, the target is
   untouched, and the walk goes on to the next older generation. The same mark is compared with the candidate's own
   manifest head (`:219-226`), so every comparison against a manifest head has one reading (`ReadStagedHighWater`,
   `:348-362`). A truncation committed between the pump's head read and its tail read lowers `MAX(sequence)` below the
   recorded head, but not the mark, so that complete archive restores. The mark has one home,
   `SqliteEventStore.ReadSequenceHighWater` (`SqliteEventStore.Append.cs:495`), which `NextSequence` also reads
   (`:489-490`). A copy with no events table reads 0.
   - **A damaged older manifest refuses.** The sink's `InvalidDataException` from that read ends the restore with
     nothing staged, as a damaged manifest of the generation itself does; the restore does not read it as "no floor".
     `FileSystemReplicationSink` still reads a one-field text that is not a number as absent (ADR-0126 decision 5),
     which lowers the floor to the next older manifest.
   - **A floor no base reaches refuses.** When the walk ends with `provenFloor` above 0, a manifest recorded a head
     that no generation with a base reaches, and the restore throws `IncompleteRestoreException` naming that head
     (`:100-107`), instead of returning `false` or publishing an older generation below it.
   - Each manifest is read from the sink at most once per restore, the candidate's own included
     (`ReadManifestOnceAsync`, `:262-272`).
7. **A generation number comes only from a successful listing.** `_generationNumber` is `long?`, null until a
   `ListGenerationsAsync` succeeds (`WalReplicationPump.cs:57`). `StartGenerationAsync` (`:206-213`) lists while it
   is null, so a retry after a failed listing lists again, and later generations count on from the listed number.
   The first generation and each restart go through `RestartGenerationAsync` (`:134`, `:177`, `:195-200`), and the
   full rotation through `StartGenerationAsync` (`:308`). `FileSystemReplicationSink.ListGenerationsAsync` enumerates
   the root and returns an empty listing only on `DirectoryNotFoundException` (`FileSystemReplicationSink.cs:112-135`).
   Up to 0.60.0 it returned one whenever `Directory.Exists` answered false, which it also does for a root it cannot
   read (an unreachable share), so a listing failure read as an empty archive and the retry above never ran.

## Consequences

- New refusals a caller can meet:
  - `ObjectDisposedException` from the writes in decision 1 once a close began. Up to 0.60.0 they committed.
  - `IncompleteRestoreException` from `RestoreFromArchiveAsync` when a manifest records a head that no generation with
    a base reaches. Up to 0.60.0 the same archive restored a stale base, or an older one, and returned `true`.
  - `InvalidDataException` when a manifest the restore's walk reads is damaged: that of a newer generation whose base
    is missing, or the nearest older one of a generation with no manifest. Up to 0.60.0 the restore read only the
    restored generation's manifest.
  - From `FileSystemReplicationSink.ListGenerationsAsync`, the failure to read a root folder that exists, where it
    returned an empty listing.
- Status changes a caller can meet: `GetReplicationStatus` returns a status after a close, where it threw
  `ObjectDisposedException`. `IsFaulted` is also true when the head read at close failed.
- What the archive holds. A `frames.wal` ends at a commit frame and holds frames of one salt pair, and
  `CommittedWalBytes` counts those bytes only. A WAL reset now starts a new generation. With two stores on one file,
  `RecordHeadAsync` can put a third manifest of the same shape. `base.db`, `frames.wal` and `manifest` keep their
  names and layout, and a `frames.wal` is still a WAL prefix that starts with its header, so each version reads the
  archives the other wrote.
- No public member changes; the public-API fixtures are unchanged. Public doc text changes on `GetReplicationStatus`,
  `ReplicationStatus`, `ReplicationManifest.CommittedWalBytes`, `RestoreFromArchiveAsync`, `IDurableReplicationSink`
  and `IncompleteRestoreException`. The changed stored behaviour and the new refusals make this a minor, 0.61.0.
- Cost. A rolled-back spill stays past the last commit until a later commit overwrites it or a rotation truncates
  it, and each pass scans its frame headers again under the gate. The result review measured 0.687 ms per tail read
  over 1213 spill frames.
- Rejected: clamping the status after close to `min(durable, head)`. It would report a durable position below what
  the sink holds.
- Rejected: one walker shared by the live tail and the restore. The restore steps past a frame with other salts so
  that a damaged middle frame still refuses; the live tail must stop at the first one. The two loops share the
  format members of decision 3 instead.
- Rejected: comparing `MAX(sequence)` with the floor. A `TruncateBelow` that removes all events makes it 0, so a
  complete base after a retention would be passed over and the restore would refuse. The high-water mark does not
  fall; the proving fact R18 restores that archive with an empty log whose next append gets the next sequence.
- Rejected: restoring only generations with a manifest. A sink on the default no-op `PutManifestAsync` records none,
  and a first generation on a fully checkpointed database ships a base and no frames, so it has none.
- Rejected: shipping a base and its first frames as one unit. The sink port puts them through two members,
  `PutBaseAsync` and `AppendFramesAsync`, so that needs a change to the public port.
- Open (pre-existing, not made worse): a truncation of all events shipped under a manifest lowers the floor to 0, so
  a later stale restart base taken before that truncation passes it and brings the deleted events back.
- Open (pre-existing, not made worse): a shred or another write that adds no event leaves the head unchanged. A
  restart base whose checkpoint predates that write ties the floor and is chosen, so the write is lost; after a shred
  the old key returns. Only a writer-side cure can see this.
- Open: a sink that persists no manifest (the default no-op `PutManifestAsync`) records no floor, so the restore
  passes over none of its generations, and #66861 stays open for that sink (opt-in per sink, ADR-0053 lines 64-65;
  `IDurableReplicationSink.cs:75-78`). An archive in which no generation the walk reaches holds a manifest also has
  floor 0 (`ReplicaRestore.cs:216`). With a sink that writes manifests that case is safe: the durable position then came only
  from a complete base, and a later restart's base is the `.db`, which only moves up by checkpoints.
- Open: after a truncation of all events, `DurableSequence` can stand above `LastSequence`. Live, this lasts until
  the next pass ships the truncation. After a close whose final flush failed, it lasts until the next open. The
  result review measured "durable 3 last 0 ... caughtUp True faulted True". Nothing is lost: the sink holds the
  truncation or the status is faulted.
- Open (pre-existing): `WalTail` checks a frame's salts and commit field, not its checksum. A commit frame torn by a
  crash over a spill region passes both checks and ships. SQLite's own recovery rule adds the cumulative checksum
  (sqlite.org/fileformat2.html, section 4.3); that is the known cure.
- Open (pre-existing, out of scope): a second store on the file with no sink keeps SQLite's autocheckpoint. An
  unbound generation can then miss frames that store checkpointed before a reset.
- Open: on Windows, a passed-over stage that an `OnConnectionOpened` hook's connection keeps open stays beside the
  target, unnamed. This is one more road to ADR-0126's open item on held stages.
- Open (pre-existing): an append that released the gate before the close began can notify after the notifier drain.
- Open (pre-existing): the checkpoint threshold does not bound a frame run held in memory, and the retry count is not
  a time bound on disposal.
