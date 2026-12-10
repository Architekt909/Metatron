# ADR-0060 - Metatron: bounded internal read paging (no unbounded materialization)

**Status:** Accepted
**Date:** 2026-06-18
**Builds on:** ADR-0005 (stream reads), ADR-0001 (read ports). Round 2 finding **M-12**.

## Context
A cold large fold over `ReadStream` / `ReadFrom` must not spike RAM proportional to event count. Whether the spike is in the kernel or a caller depends on whether the read path yields lazily or materializes eagerly (e.g. an internal `SELECT … ToList()` before returning).

## Decision
Make the read path **stream/page internally** so a large fold stays bounded, after confirming lazy-vs-eager against the live code. The public API stance is **internal paging only** - no public paged overload is exposed as a feature surface unless a real consumer needs it (keeps the read surface minimal). Shares the streaming plumbing with the async reads in ADR-0058.

## Consequences
- (+) Million-event folds stay memory-bounded without a new public API.
- (−) None material; the bound is internal.
- (=) Existing read semantics unchanged from the caller's perspective.

**Versioning:** internal/behavioral → minor bump on landing.
