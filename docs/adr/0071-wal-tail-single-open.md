# ADR-0071 - Metatron: WAL-tail single-open (close the TOCTOU window)

**Status:** Accepted
**Date:** 2026-06-18
**Builds on:** ADR-0029 (durable replication), ADR-0042 (replication realigns on WAL shrink). Round 2 finding **M-22-adjacent** (MINOR; mitigated).

## Context
The WAL-tail read measures the file's length, then separately opens it - a time-of-check/time-of-use window where it could change between the two reads. It is already mitigated by the WAL-shrink realign/retry path, so it is not a live bug.

## Decision
**Close the window in code** rather than document around it (code change over doc change): open the WAL stream **once** for both length and range so the check and use share one handle.

## Consequences
- (+) The TOCTOU window is removed outright, not merely mitigated.
- (=) The realign/retry path remains as defense-in-depth.

**Versioning:** internal/correctness → minor bump on landing.
