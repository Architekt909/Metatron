# ADR-0067 - Metatron: bounded per-stream data-key cache

**Status:** Accepted
**Date:** 2026-06-18
**Builds on:** ADR-0018 (per-stream data keys), ADR-0038 (zero key material on dispose). Round 2 finding (new; **DESIGN**).

## Context
The unwrapped per-stream data keys are cached in a plain unbounded `Dictionary` (`_dataKeys`) with no eviction; a store touching millions of distinct streams accumulates keys → OOM.

## Decision
Replace the unbounded cache with a **bounded LRU** whose eviction path **zeros the evicted key** (`CryptographicOperations.ZeroMemory`) - otherwise eviction leaks key bytes back into the heap that ADR-0038 is careful to scrub. Eviction zeroing respects the live-key-cache guard (M-32): a key a concurrent reader still holds is not zeroed. Bound configurable; default decided at spec time (measurement-first).

## Consequences
- (+) High-cardinality stores stay memory-bounded; key hygiene preserved on eviction.
- (−) Eviction must coordinate with the key gate / live-key guard; covered by tests.
- (=) Dispose-time zeroing (ADR-0038) unchanged.

**Versioning:** internal/behavioral → minor bump on landing.
