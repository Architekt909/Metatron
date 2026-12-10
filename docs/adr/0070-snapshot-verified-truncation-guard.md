# ADR-0070 - Metatron: snapshot-verified truncation guard

**Status:** Accepted
**Date:** 2026-06-18
**Builds on:** ADR-0007 (`TruncateBelow` / compaction), ADR-0048 (rebuild refuses to lie about a truncated log). Round 2 finding **M-23**.

## Context
`TruncateBelow` permanently deletes events up to a **caller-asserted** `coveredThroughSequence`; it does not verify that the snapshots needed to reconstruct earlier state actually exist. A single retention-policy bug deletes uncovered history irreversibly and later surfaces `TruncatedHistoryException` with no recovery. ADR-0048 gave the *read* side this rigor; the destructive *write* side still trusts the caller.

## Decision
Add a **safe overload** that verifies the covering snapshot rows exist **before** deleting. Keep the raw numeric overload but label it **consumer-asserted** in XML docs. Mirrors ADR-0048 on the irreversible path. Golden test: the safe overload refuses an uncovered truncation.

## Consequences
- (+) The highest-stakes (irreversible) maintenance op stops being honor-system.
- (−) The safe overload reads snapshot metadata before deleting; negligible cost on a maintenance path.
- (=) The numeric overload remains for callers that have already proven coverage.

**Versioning:** additive overload + docs → minor bump on landing.
