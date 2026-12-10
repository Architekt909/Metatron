# ADR-0048 - Metatron: plain Rebuild carries the truncation guard (refines ADR-0009)

**Status:** Accepted · **Superseded in part by [ADR-0122](0122-a-rebuild-checks-each-page-against-the-head-it-read-first.md)** (the empty-log limit, for a rebuild with a snapshot store)
**Date:** 2026-06-17
**Refines:** ADR-0009 (replay-to-sequence / time-travel) and ADR-0007 (snapshots). Changes the documented
contract of `Replayer.Rebuild` (and, transitively, `RebuildFromSnapshot`'s no-snapshot fallback) from
"silently folds from the lowest surviving event" to "fails loud on a truncated prefix." Release-hardening
cross-model audit finding **N-01**.

## Context
`Replayer.RebuildTo` (ADR-0009) probes retention with one bounded read and throws `TruncatedHistoryException`
when maintenance truncation scavenged events the rebuild needs and no covering snapshot bridges the gap. But
the plain, most-copied method -

```csharp
public void Rebuild(IProjection projection, long throughSequence = long.MaxValue)
{
    projection.Reset();
    FoldFrom(projection, afterSequence: 0, throughSequence); // folded from 0 with NO retention probe
}
```

\- folded from sequence 0 with no probe. After a prefix truncation (`Maintenance.TruncateBelow`), the lowest
surviving event is no longer sequence 1, so `Rebuild` quietly folded only the surviving suffix and returned a
projection that is missing its prefix - wrong state, with no exception, no signal. Every README/sample/quickstart
teaches `Rebuild`, so this was the easy-to-hit footgun. `RebuildFromSnapshot` inherited it: when it finds no
usable snapshot it falls back to `Rebuild`, so the same silent partial state leaked through that door too.

The spec previously recorded `RebuildFromSnapshot` as deliberately "lenient (no guard)". On review that
leniency is only correct *when a snapshot covers the dropped prefix* (the snapshot carries it); with no
snapshot and a truncated prefix the state is genuinely unreachable, and returning a partial fold is a bug, not
a feature.

## Decision
`Rebuild` carries the **same from-scratch retention guard** as `RebuildTo`, via a single shared helper so the
two paths cannot drift:

```csharp
private void GuardAgainstTruncatedPrefix(string projectionName, long throughSequence)
{
    if (throughSequence < 1) return;                 // empty state needs no events
    var probe = _log.ReadFrom(0, 1);
    var firstAvailable = probe.Count == 0 ? 0L : probe[0].Sequence;
    if (firstAvailable > 1)
        throw new TruncatedHistoryException(projectionName, throughSequence, firstAvailable, "… from scratch …");
}
```

`Rebuild` calls it before folding. `RebuildTo`'s no-snapshot path now delegates the scratch guard to `Rebuild`
(its inline duplicate is removed), so there is exactly one from-scratch guard implementation. `RebuildAll`
(a thin loop over `Rebuild`) and `RebuildFromSnapshot`'s fall-back-to-full path inherit it automatically.

Behavior precisely:
- A from-scratch rebuild (`Rebuild` / `RebuildAll` / `RebuildFromSnapshot` with no usable snapshot) over a
  log whose lowest retained sequence is > 1 throws `TruncatedHistoryException` (the same dedicated type, so a
  consumer catches "beyond retained history" precisely).
- `RebuildFromSnapshot` that DOES resume from a covering snapshot is unaffected (the snapshot carries the
  prefix - its leniency is correct there).
- Folding to the empty state (`throughSequence == 0`) is always allowed (no events needed).
- A genuinely empty log (lowest retained 0, indistinguishable from a full truncation at the port) folds to the
  empty state and does not trip the guard - same honest limit ADR-0009 already documents; `TruncateBelow`'s
  snapshot-coverage contract is what makes a full truncation safe.

## Honest scope
This is a behavior change on the `0.x` line: code that relied on `Rebuild` quietly returning partial state
after a truncation now gets an exception. That reliance was a latent bug (the state was wrong), so the change
is corrective. `TruncatedHistoryException` derives from `InvalidOperationException`, so a broad catch still
catches it; a consumer wanting the old "best-effort partial fold" can read the surviving suffix directly via
`IEventLog.ReadFrom`.

## Executable proof
`tests/Metatron.Tests/RebuildTruncationGuardTests.cs`:
- `Plain_Rebuild_over_a_truncated_prefix_fails_loud_instead_of_returning_partial_state` - snapshot at 2,
  truncate 1..2, then plain `Rebuild` throws `TruncatedHistoryException` (`FirstRetainedSequence == 3`) where
  it previously returned `Sum` missing the dropped prefix; the snapshot escape hatch still reaches the exact
  full state.
- `RebuildAll_propagates_the_truncation_guard` and
  `RebuildFromSnapshot_fallback_over_a_truncated_log_with_no_snapshot_fails_loud` - the guard reaches both
  derived doors.
- `Plain_Rebuild_over_an_intact_log_is_unaffected`, `Rebuild_to_the_empty_state_is_always_reachable_even_after_truncation`,
  and `Rebuild_over_an_empty_log_is_the_empty_state_not_a_truncation_error` - the guard fires ONLY on a real
  truncated prefix.

The existing `ReplayTests`, `ReplayToSequenceTests`, `SnapshotTruncateTests`, `CatchUpPumpTests`, the consumer
scenarios, and DragonSlime's consumer-seat suite stay green (none rebuild a truncated log from scratch).

## Consequences
- (+) The most-copied replay method fails loud on a truncated prefix instead of silently returning wrong
  state; the fix reaches `RebuildAll` and the snapshot fallback for free.
- (+) One shared guard helper - `Rebuild` and `RebuildTo` cannot drift; `RebuildTo`'s duplicated inline guard
  is deleted.
- (+) No public API change (the new helper is private; `Rebuild`'s signature is unchanged). The public-API
  goldens are unchanged.
- (−) `Rebuild` now issues one bounded single-row read (`ReadFrom(0, 1)`) before folding - negligible against
  the fold itself, and it is the same probe `RebuildTo` already pays.

**Versioning:** behavior change, no public surface change → patch bump on the next release-hardening publish
(deferred to the owner's batch publish; this commit does not bump or publish).
