# ADR-0056 - Metatron: batch (multi-event) append

**Status:** Accepted
**Date:** 2026-06-18
**Builds on:** ADR-0001 (`IEventWriter`), ADR-0006 (writer trio), ADR-0017 (hash chain), ADR-0025 (head anchor). Round 2 finding **B-04**.

## Context
`Append` is single-event: one transaction, one chain-walk, one anchor update, one fsync per event. High-rate producers - 60 Hz game loops, multi-event agent turns - are capped at the disk's fsync rate. This is a real day-1 need for the target consumers, not a someday-maybe.

## Decision
Add `Append(IReadOnlyList<EventData>)` (exact signature confirmed against the live writer at spec time) that commits the batch under **one transaction, one chain-walk, one anchor update, one fsync**, preserving the synchronous "blocks until durable, throws on failure" contract. Sequencing within the batch is contiguous and assigned by the single writer (replay determinism unaffected).

## Consequences
- (+) Throughput ceiling rises with batch size; burst producers stop paying per-event fsync.
- (+) Same durability and ordering guarantees as single append.
- (−) A failed batch is all-or-nothing (one transaction); documented.
- (=) No public throughput number ships until benchmarked (claims-audit gate; CC produces the figure).

**Versioning:** additive API → minor bump on landing.
