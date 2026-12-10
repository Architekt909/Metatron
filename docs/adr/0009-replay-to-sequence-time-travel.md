# ADR-0009 - Metatron: replay-to-sequence / time-travel utility

**Status:** Accepted · **Refined by [ADR-0122](0122-a-rebuild-checks-each-page-against-the-head-it-read-first.md)** (the refusal also covers events that leave the log while a rebuild reads)
**Date:** 2026-06-11
**Builds on:** ADR-0001 (replay-to-sequence stays exact - the invariant this productizes), ADR-0007
(snapshots + `RebuildFromSnapshot`). Roadmap Tier 1 #2.

## Context
"Show me the state as of point X in the past" is the flagship feature of two consumers, and both
implement the same underlying operation independently:
- **One consumer**: point-in-time history queries - fold a projection (or the whole projected
  state) up to a chosen sequence and read the result.
- **Another consumer**: spin up throwaway projections, fold the log to a sequence via `Replayer`,
  read the as-of snapshot, clean up.

The kernel already guarantees the invariant (replay-to-sequence is exact, per ADR-0001 and the
golden oracle) but offers no convenience for *using* it: `Replayer.Rebuild(projection,
throughSequence)` exists, while the ephemeral-rebuild pattern (fresh projection instances, fold to
N, read, discard - optionally accelerated from the latest snapshot at or below N) is rebuilt per
consumer. The pattern is pure events/log/replay - it passes the litmus. It is also the
three-line demo that sells the library to an outside audience ("time-travel your state").

## Decision
- Add a first-class **time-travel utility** to the core `Replayer` surface: rebuild a projection
  (or a set of projections) to an exact sequence, choosing the fastest correct path automatically -
  from scratch, or from the latest snapshot whose watermark ≤ target sequence (via
  `RebuildFromSnapshot`), refusing loudly if truncation has removed events below the target with no
  covering snapshot (the retention guard one consumer hand-rolled).
- Shape (`Replayer.RebuildTo(projection, sequence)` plus an ephemeral-rebuild helper that takes
  projection factories) is fixed in the spec when the slice starts; the two consumers' call
  sites are the acceptance test - both must be expressible as thin wrappers over it.
- Covered by property tests (state at N via this utility ≡ fold 1..N) and a golden oracle case.

**Versioning:** additive API → minor bump on landing.

## Consequences
- (+) The kernel's deepest invariant becomes a usable feature instead of a pattern every consumer
  re-derives; both consumers delete duplicate logic.
- (+) The truncation guard (don't silently time-travel across scavenged history) lives in one
  audited place instead of per-consumer.
- (+) Flagship open-source demo material.
- (−) The utility must stay policy-free: *which* sequence to rebuild to, and what to do with the
  state, remain consumer concerns (no query layer, per the roadmap NOTs).
