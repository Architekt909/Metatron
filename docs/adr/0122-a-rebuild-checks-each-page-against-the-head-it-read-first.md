# ADR-0122: a rebuild checks each page against the head it read first

**Status:** Accepted
**Date:** 2026-12-10
**Supersedes in part:** [ADR-0048](0048-rebuild-carries-the-truncation-guard.md), its limit at lines 60-62: "A genuinely
empty log (lowest retained 0, indistinguishable from a full truncation at the port) folds to the empty state and does
not trip the guard". When a snapshot store holding the projection is passed, the newest snapshot's watermark now tells
an emptied log from a log never written, and a rebuild to a target of 1 or more below that watermark refuses, unless a
snapshot sits at the target. The limit still holds for a plain `Rebuild`, which takes no snapshot store. The rest of
ADR-0048 stands.
**Refines:** [ADR-0009](0009-replay-to-sequence-time-travel.md), lines 26-28: "refusing loudly if truncation has
removed events below the target with no covering snapshot". The refusal now also covers events that leave the log
while the rebuild reads. [ADR-0047](0047-snapshot-resume-reads-one-blob.md), line 72: a resume reads one snapshot
blob. That still holds on the stores Metatron ships; the new watermark read goes through `ISnapshotStore.ListInfo`
([ADR-0087](0087-snapshot-metadata-listing-and-package-docs.md), lines 41-43), whose default body loads every blob.

## Context

`Replayer` folds the log in pages through `IEventLog.ReadFrom(afterSequence, limit)`. Each page is its own read. Up to
0.58.0, the retention guards probed the lowest retained sequence one time, before the first page, and the fold then
trusted every page it read. Three faults followed.

- **A truncation that commits while a rebuild reads.** `TruncateBelow` can commit between two pages. The next page
  then starts above the events the fold had not read, and the rebuild returned a state without them and no error.
- **An emptied log with a snapshot store.** After `TruncateBelow` removed every event, `RebuildTo(p, target,
  snapshots)` with a target between two snapshots restored the older snapshot, read an empty log, and returned the
  older state as the state at the target. The lowest retained sequence of an emptied log is 0, as for a log never
  written, and `LastSequence` is 0 too (`SqliteEventStore` reads `COALESCE(MAX(sequence), 0)`), so neither could tell
  the two apart.
- **A short page.** `IEventLog.ReadFrom` promises at most `limit` events. The fold ended at the first page shorter
  than it asked for, so over a log that caps its pages, `Rebuild` returned the state at the end of the first page as
  the requested state. `CatchUpPump` already read on to an empty page.

## Decision

1. **Read the head first.** Before its guards, every rebuild to a target of 1 or more reads the log's last sequence
   (`IEventLog.LastSequence`). When that is 0 and a snapshot store is passed, it also reads the watermark of the
   projection's newest snapshot, taken as evidence that the log held events through it. A failed read throws; it never
   reads as 0. `Rebuild`, `RebuildTo`, `RebuildFromSnapshot` and `RebuildEphemeral` read it for their one projection,
   and the snapshot resume and the fold from empty check their pages against that head. `RebuildAll` reads the log's
   last sequence once, before its first projection, and folds every projection against it, so a truncation between
   two projections makes the later one refuse instead of returning at another position.
2. **One bound for applying and for completing.** The fold applies, and owes, every event after its cursor up to the
   target or the head read first, whichever is lower. An event appended while the rebuild reads is not applied, so a
   rebuild that returns stops at the target or at a head the log had.
3. **Check every page against what is owed.** A page that starts above the next owed sequence did not return the events
   below its first one. An empty page returned none of the owed events. Either one gets a single-row read of the lowest
   retained sequence. Truncation removes a prefix, so a lowest retained sequence above the cursor, or a log with no
   event, proves the owed events were removed: the rebuild throws `TruncatedHistoryException`. A lowest retained
   sequence at or below the cursor means a gap the log itself holds, and the fold goes on. A page that returns every
   owed sequence costs no extra read.
4. **Detect, do not lock.** Each page stays its own short read, checked against a bound read first, as keyset paging
   does. No read is held open across pages, and `IEventLog` gains no member.
5. **A short page ends the fold only at the bound.** A page shorter than the fold asked for ends the fold only when
   its last sequence reaches the bound of point 2. Any other page is followed by the next read, and an empty page
   ends the fold after its check.
6. **The watermark comes from the metadata listing.** The newest watermark is the last entry of
   `ISnapshotStore.ListInfo`, so the head read loads no snapshot blob. The restore loads the one blob it resumes from,
   and an unreadable newer blob does not block an older one.
7. **The refusal says what the rebuild saw and what to do.** The message names the owed range it did not receive and
   the lowest retained sequence, or that the log holds no event. When only the snapshot store showed the owed events,
   a retry reads the same log and refuses again, so the step names a rebuild to the newest watermark or later, or a
   backup. Otherwise the step names a snapshot from the lowest usable watermark to the target, or a backup.
   `TruncatedHistoryException` keeps its constructor and its properties.

## Consequences

- A rebuild that returned a state missing events, or an earlier snapshot's state as the target's, now throws
  `TruncatedHistoryException`. No public member changes, so this ships as a patch.
- A rebuild that throws after its fold began leaves the projection holding the restored snapshot's state, if any, and
  the events it applied before the refusal.
- A rebuild returns the state at its target or at the head it read first; it no longer folds events appended while
  it reads. A later rebuild or a catch-up applies them.
- Every rebuild to a target of 1 or more reads `LastSequence` before its guards. A rebuild with a snapshot store over
  a log that holds no event also calls `ListInfo`. A third-party store that keeps the port's default `ListInfo` loads
  every blob there; `SqliteSnapshotStore` and `InMemorySnapshotStore` load none.
- A plain `Rebuild` over a log that truncation emptied still returns the empty state; the README and the time-travel
  spec say so and name the snapshot store as the way through.
- `CheckedPage`, `CatchUpPump`, `IEventLog`, `ISnapshotStore` and the guards' own messages are unchanged.
- Rejected: holding one read snapshot across every page. The `Replayer` sees only `IEventLog`, so it needs a new port
  member, and a read held open across a long fold keeps SQLite's write-ahead log from being checkpointed past it.
- Rejected: `LastSequence` as the floor of an emptied log. It is 0 after a full truncation, so it cannot tell an
  emptied log from a log never written.
- Rejected: `TryLoadLatest` for the newest watermark. It loads the newest blob, a second blob on every snapshot
  rebuild over a log that holds no event, and an unreadable newest blob then blocks the restore of an older one.
- Rejected: raising the bound to the highest sequence a page returned. A batch append can extend past a page, so a
  truncation that then empties the log leaves the fold at a sequence inside the batch, a head the log never had; a
  second read of `LastSequence` to raise the bound reads 0 after a full truncation.
- Rejected: reading on to an empty page on every fold. It costs one more read on every fold that ends on a short page;
  the bound in point 5 costs none on a log that serves full pages.
- Open: a consumer that deletes the newest snapshot after a full truncation removes the evidence; a rebuild to a
  target above the newest remaining snapshot then returns that snapshot's state.
- Open: `ISnapshotStore.Save` checks no watermark, so a snapshot whose watermark is above the history the log held
  makes a rebuild over a log that holds no event refuse.
- Open: over a third-party log with holes, a truncation that removes only events at or below the restored snapshot's
  watermark, before the first tail page, refuses a rebuild that misses no event; the retry refuses in the snapshot-gap
  guard.
- Open: a projection that dropped `ISnapshotable` while its snapshots remain gets a step that names a rebuild to the
  newest watermark, which refuses again.
