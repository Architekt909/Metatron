# ADR-0062 - Metatron: cross-process busy handling (busy_timeout + typed error)

**Status:** Accepted
**Date:** 2026-06-18
**Builds on:** ADR-0032 (cross-process-safe append), ADR-0039 (CLI error taxonomy). Round 2 finding (new; **A5** adjacent).

## Context
No `PRAGMA busy_timeout` is set, so brief cross-process / VACUUM contention surfaces raw `SQLITE_BUSY` immediately, and that error is **untyped** - a consumer cannot distinguish "someone else was writing, retry" from "the file is corrupt." This pairs with the separate second-writer guard (M-03): that refuses a *wrong* writer loudly; this handles *legitimate* brief contention gracefully.

## Decision
- Expose a `BusyTimeoutMs` option (default decided at spec time) and set `PRAGMA busy_timeout` on connection open, so brief contention waits instead of failing instantly.
- **Translate a terminal busy into a typed exception** (e.g. `StoreBusyException`) at the adapter boundary, distinct from corruption.

## Consequences
- (+) "Busy" and "corrupt" stop looking identical to a consumer; busy becomes catchable/retryable.
- (+) No conflict with the single-writer-preferred stance; only makes the contended case honest.
- (=) Default timeout value is set at spec time, not invented here.

**Versioning:** additive option + error type → minor bump on landing.
