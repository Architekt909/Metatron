# ADR-0066 - Metatron: consumer-supplied idempotency key

**Status:** Accepted · **Superseded in part by [ADR-0121](0121-a-stream-id-holds-no-nul-and-no-unpaired-surrogate.md)** (a stream id holds no NUL and no unpaired surrogate)
**Date:** 2026-06-18
**Builds on:** ADR-0013 (expected-version append), ADR-0001 (`EventData`). Round 2 finding **M-04-adjacent**.

## Context
An append can commit on disk but die before the caller gets acknowledgement; from the caller's side it looks failed, so a retry writes the same logical event twice. Expected-version does not protect ambiguous-failure retries on the plain append path.

## Decision
Add an **optional consumer-supplied idempotency key** (a caller-generated id, reused across retries) on `EventData`, with a **unique constraint scoped by stream**. A retry carrying the same key hits the constraint and returns a **defined idempotent result** (the existing sequence, a no-op success), never a duplicate row and never a generic error. This is the mechanism that makes ADR-0065's external-store at-least-once safe (effectively-once).

## Consequences
- (+) Retries into an ambiguous failure become write-once.
- (−) Schema migration adds the per-stream unique index; existing rows unaffected (key is optional/nullable).
- (=) Pairs with ADR-0065; ships alongside it.

**Versioning:** additive field + index migration → minor bump on landing.
