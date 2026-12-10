# ADR-0057 - Metatron: correlation/causation read ports + index

**Status:** Accepted
**Date:** 2026-06-18
**Builds on:** ADR-0011 (envelope correlation/causation metadata), ADR-0001/0005 (read ports). Round 2 finding **B-05**.

## Context
Correlation and causation ids are recorded and folded into the tamper-evident chain, but there is no way to *query* them: tracing cause-and-effect requires an O(N) scan with no covering index and no read method. The metadata is trustworthy but not reachable.

## Decision
Add `ReadByCorrelation` / `ReadById` read ports plus a covering index (exact names/shape confirmed at spec time). These are read ports in the same category as the existing `ReadStream` / `ReadFrom` - **not** a query DSL or HTTP/GraphQL layer (the NOTs list is untouched).

## Consequences
- (+) Cause-and-effect tracing becomes a direct indexed lookup instead of a full scan.
- (−) The covering index adds a small per-append maintenance cost; accepted.
- (=) README may claim queryable cause/effect tracing only after the ports + index ship (claims-audit gate).

**Versioning:** additive API + index migration → minor bump on landing.
