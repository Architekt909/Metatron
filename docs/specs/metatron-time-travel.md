# Spec - Metatron time-travel (rebuild to a sequence)

> The time-travel surface on `Replayer`. The *why* lives in
> [ADR-0009](../adr/0009-replay-to-sequence-time-travel.md); this is the *what* and *how*. The underlying invariant
> (replay to a sequence is exact) is ADR-0001's. Snapshots and `RebuildFromSnapshot` are specified in
> [metatron-substrate-lifecycle.md](./metatron-substrate-lifecycle.md).

## Model

Metatron always guaranteed "the state as of sequence N", but consumers had to build it themselves: a fresh
projection, folded to N, read, then thrown away, plus their own guard against truncated history. Both now live in one
tested place. The utility makes no policy: *which* sequence to rebuild to, and what to do with the state, stay the
consumer's decisions.

## Surface (`Replayer`, package `Metatron`)

| Member | Contract |
| --- | --- |
| `void RebuildTo(IProjection projection, long throughSequence, ISnapshotStore? snapshots = null)` | Rebuilds to the exact state as of `throughSequence` and picks the fastest correct path by itself: the newest usable snapshot (its watermark ≤ the target, the projection is `ISnapshotable`, and a store was passed), or else a fold from scratch. It refuses loudly with `TruncatedHistoryException` (carrying `ProjectionName`, `RequestedSequence` and `FirstRetainedSequence`) when truncation removed events it needs and no snapshot covers them. A negative target throws `ArgumentOutOfRangeException`. |
| `TProjection RebuildEphemeral<TProjection>(Func<TProjection> projectionFactory, long throughSequence, ISnapshotStore? snapshots = null) where TProjection : class, IProjection` | The throwaway pattern: creates an instance, calls `RebuildTo` on it, and returns it. A consumer's "state at a point in time" endpoint is a thin wrapper over this. |

A target past the head is an upper bound, not a requirement, as with `Rebuild`: rebuilding "to" a sequence beyond the
newest event gives the head state. Target 0 is the empty state and is always reachable.

## The retention guard

One bounded read (`ReadFrom(0, 1)`) finds the lowest retained sequence, `firstAvailable` (0 when the log holds no
events). Then:

- **Snapshot path** (the newest snapshot with watermark `w ≤ target`): the fold needs the tail `(w, target]`. It
  refuses if `w < target` and `firstAvailable > w + 1`: truncation opened a gap between the watermark and the
  retained tail.
- **Scratch path**: the fold needs `1..target` intact. It refuses if `target ≥ 1` and `firstAvailable > 1`.

`Rebuild`, `RebuildAll` and `RebuildFromSnapshot` use the same guards
([ADR-0048](../adr/0048-rebuild-carries-the-truncation-guard.md)). Every fold from empty (`Rebuild`, `RebuildAll`, and
the fallback of `RebuildFromSnapshot` and `RebuildTo` when no snapshot is usable) runs the scratch-path guard, through
one private helper, `GuardAgainstTruncatedPrefix`. So a rebuild from scratch over a truncated prefix refuses loudly
with `TruncatedHistoryException` instead of returning a state that is missing the prefix. Every resume from a snapshot
(`RebuildFromSnapshot` and `RebuildTo`) runs the snapshot-path guard. Resuming from a snapshot over a truncated prefix
is allowed, because that is the point: the snapshot carries the removed prefix. The empty state (target 0) needs no
events and is always reachable.

**The page check.** Each page of the fold is its own read, so a truncation can commit while a rebuild reads. Before its
guards, a rebuild reads the log's last sequence (`IEventLog.LastSequence`); `RebuildAll` reads it once for every
projection it folds. When that is 0 and a snapshot store is passed, it also reads the watermark of the projection's
newest snapshot (`ISnapshotStore.ListInfo`), taken as evidence that the log once held events through it. The fold
applies, and owes, every event after its cursor up to the target or that head, whichever is lower, so an event
appended while the rebuild reads is not applied, and a rebuild that returns stops at the target or at a head the log
had. A page that starts above the next owed sequence, or an empty page while owed events remain, gets one more
bounded read of the lowest retained sequence. If that is above the cursor, or the log holds no event, the rebuild
refuses with `TruncatedHistoryException`, naming the owed range it did not receive. If it is at or below the cursor,
the missing sequences are a gap the log itself holds, and the fold goes on. A page that returns every owed sequence
needs no extra read.

**The limit.** A plain `Rebuild` takes no snapshot store. Over a log that truncation emptied, it reads an empty log
and returns the empty state. Pass the snapshot store to `RebuildTo` or `RebuildFromSnapshot`.

## Invariant (property-tested, and pinned by a golden)

For any event list, target and snapshot watermark, `RebuildTo`, from scratch or from a snapshot, gives exactly the
state of folding sequences `1..min(target, head)`
(`ReplayToSequenceTests.Property_state_at_n_via_time_travel_equals_the_plain_fold_of_one_through_n`). The committed
replay golden also pins a time-travel constant: folding `event-log.ndjson` through sequence 4 must equal
`OracleScenario.ExpectedSumThroughSequence4`.

## Design decisions (within ADR-0009)

- **The guard throws its own type, `TruncatedHistoryException`,** with the missing range spelled out. A consumer's
  point-in-time read maps "beyond retained history" to a structured response. A plain `InvalidOperationException`
  could not be told apart from other failures, such as a codec misconfiguration, and catching it would turn those
  into false "history unavailable" answers. `ConcurrencyException` has its own type for the same reason: callers
  branch on it. The type derives from `InvalidOperationException`, so an older `catch` of that type still works, and
  it carries `ProjectionName`, `RequestedSequence` and `FirstRetainedSequence`: everything a structured response
  needs.
- **Plain `Rebuild` is guarded too** (ADR-0048). It is the most copied replay method, so without the guard it would
  silently return a state missing its prefix after a truncation. `RebuildFromSnapshot` refuses under the same conditions
  as `RebuildTo`. `RebuildTo` remains the explicit guarded entry point, with the most detailed message. All the folds
  share one private guard for each path and one restore-and-fold helper, so their behavior cannot drift apart.
- **One throwaway helper, not a set of overloads.** `RebuildAll` exists for a set of projections, and folding N
  factories is a loop the consumer can write; no efficiency gain today justifies more surface.
- **`TProjection : class`.** A struct projection would change copies of itself, not the value the caller holds; the
  constraint makes that mistake impossible to write.
