# ADR-0064 - Metatron: snapshot state versioning (reject stale-format restore)

**Status:** Accepted
**Date:** 2026-06-18
**Builds on:** ADR-0007 (snapshots), ADR-0047 (snapshot resume), ADR-0048 (rebuild refuses to lie about a truncated log). Round 2 finding **M-26**.

## Context
`Snapshot` carries `ProjectionName`, `ThroughSequence`, opaque `byte[] State`, `CreatedAt` - but **no version**. After a projection's shape drifts, an old snapshot restores into changed code silently (wrong-but-plausible state) and keeps folding forward; worse after a truncation, where the original events are gone and a rebuild cannot recover. No snapshot analog of event upcasting.

## Decision
Add an optional **`StateVersion`** to `Snapshot` and `ISnapshotable`, **consumer-supplied** (the State blob is opaque; only the consumer knows its schema). Metatron stores it beside the blob and compares on restore; on **mismatch it refuses loudly** (typed exception) and forces a full `Rebuild` from events - the same fail-closed philosophy as ADR-0048. The mismatch-after-truncation case (cannot trust the snapshot, cannot rebuild) is an inherent dead-end and also throws, never guesses.

## Consequences
- (+) A stale-format save is caught instead of silently misread.
- (−) Schema migration adds a `state_version` column; existing unversioned snapshots default to a documented legacy/version-0 policy (set at spec time).
- (=) Restore semantics unchanged when versions match.

**Versioning:** additive field + migration → minor bump on landing.
