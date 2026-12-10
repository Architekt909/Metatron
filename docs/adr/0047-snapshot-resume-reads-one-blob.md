# ADR-0047 - Metatron: snapshot resume reads only the one blob it needs (refines ADR-0007)

**Status:** Accepted
**Date:** 2026-06-17
**Refines:** ADR-0007 (substrate lifecycle - snapshots). Additive: a new `ISnapshotStore` member; no change to
existing members, the on-disk `snapshots` schema, or resume semantics. Release-hardening cross-model audit
finding **M-25**.

## Context
Resume-from-snapshot replay (`Replayer.RebuildFromSnapshot` / `RebuildTo`) picks the newest snapshot whose
watermark does not overshoot the target sequence, restores it, and folds only the tail after that watermark
(ADR-0007). To find that snapshot, the Replayer called `ISnapshotStore.List(name)` and scanned the result for
the highest `ThroughSequence <= target`.

`SqliteSnapshotStore.List` runs `SELECT name, through_sequence, state, created_at … WHERE name = ?` - it
materializes **every** snapshot row for the projection, including the opaque `state` BLOB of each. A
long-lived projection keeps many watermarks (a snapshot every K events is the documented cadence), and the
blobs are arbitrarily large (the consumer's whole captured state). So a cold replay deserialized O(N) blobs
purely to discard all but one - an O(N) allocation and disk-read cost on the exact path (startup / time-travel)
where it hurts most (M-25).

## Decision
Add a bounded retrieval to the port and use it on the resume path:

```csharp
// ISnapshotStore
Snapshot? TryLoadLatestBefore(string projectionName, long throughSequence);
```

It returns the highest-watermark snapshot with `ThroughSequence <= throughSequence`, or `null`. The SQLite
store serves it with an index range seek that reads exactly one row:

```sql
SELECT name, through_sequence, state, created_at
FROM snapshots
WHERE name = $name AND through_sequence <= $seq
ORDER BY through_sequence DESC
LIMIT 1;
```

`WHERE through_sequence <= $seq` then `ORDER BY through_sequence DESC LIMIT 1` walks the
`(name, through_sequence)` primary-key index backwards from the target and stops at the first hit - **one**
blob deserialized, never the whole set. `Replayer.BestSnapshot` now calls `TryLoadLatestBefore` instead of
`List` + manual scan. `InMemorySnapshotStore` implements the same semantics (its dictionary scan is already
O(N); the parity that matters is the selection rule, so the double cannot drift from the real store).

## Honest scope
- The win is on the SQLite store (index-only single-row read vs full-table materialize). The in-memory double
  still iterates its dictionary - it is a test/contract double, not a production substrate, and its blobs live
  in memory already.
- Existing members (`List`, `TryLoadLatest`, `TryLoad`) are unchanged: `List` is still the right call when a
  caller genuinely needs every watermark (e.g. retention/GC over snapshots).
- Resume SEMANTICS are identical to before - same snapshot chosen, same folded tail, same deterministic state.
  Only the retrieval cost changed.

## Executable proof
- `tests/Metatron.Tests/Contracts/SnapshotStoreContractTests.cs` - cross-implementation parity for
  `TryLoadLatestBefore` (newest at or below target; inclusive of an exact watermark; highest when the target is
  above all; null when below all; isolated by projection name), inherited by BOTH the SQLite store and the
  in-memory double.
- `tests/Metatron.Tests/SnapshotLoadLatestBeforeTests.cs`:
  - `Replayer_resumes_from_the_correct_latest_before_snapshot` and
    `…picks_the_highest_snapshot_at_or_below_a_target_between_watermarks` - correctness: the resumed state
    equals the full fold to the target.
  - `Resume_deserializes_exactly_one_snapshot_blob_regardless_of_how_many_exist` - a counting store proves the
    resume path materializes exactly ONE blob with 50 snapshots stored, and never calls `List`.
  - `Sqlite_resume_reads_one_blob_where_listing_would_read_all_of_them` - MEASURED against the real store:
    with N=40 blobs of 4 KiB, the old `List` path materializes 163,840 bytes; `TryLoadLatestBefore` reads 4,096
    (40× fewer). Parity-or-better confirmed (strictly better: O(1) vs O(N) blobs).

## Consequences
- (+) Cold replay / time-travel resume reads ONE snapshot blob instead of every one - O(1) vs O(N) bytes
  materialized; the gain grows with snapshot count and blob size.
- (+) Additive, backward-compatible API; existing callers and the on-disk format are untouched.
- (−) One new public member every `ISnapshotStore` implementor must supply. The two shipped stores implement
  it; a consumer's custom store adds a four-line bounded query. The public-API golden gains exactly the one
  member line in three files (interface + two implementations).

**Versioning:** additive public API → MINOR bump on the next release-hardening publish (deferred to the
owner's batch publish; this commit does not bump or publish).
