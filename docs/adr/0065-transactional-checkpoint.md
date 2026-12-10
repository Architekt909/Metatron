# ADR-0065 - Metatron: transactional checkpoint (atomic apply + checkpoint)

**Status:** Accepted
**Date:** 2026-06-18
**Builds on:** ADR-0008 (catch-up pump + checkpoints), ADR-0066 (idempotency key). Round 2 finding **M-44-adjacent**.

## Context
A durable projection applies an event then writes a checkpoint ("processed up to N"). Those are two operations; a crash between them reprocesses the last event (at-least-once), corrupting a non-idempotent read model. Exactly-once *delivery* is impossible in general; exactly-once *processing* is achievable when apply and checkpoint commit in one transaction - which is only possible when both live in the same transactional store.

## Decision
Add a **transactional-checkpoint path**: when the read model is co-located in Metatron's SQLite database, the consumer's apply and the checkpoint advance commit in **one SQLite transaction** (exact `CatchUpPump` / `ICheckpointStore` shape confirmed against the live code first). This is the single feature. Coverage of the rest is by existing mechanisms, not new builds:
- **External-store projections:** at-least-once made safe by idempotent apply via the consumer idempotency key (ADR-0066) - no new code.
- **Side-effecting projections (external actions):** strict exactly-once is impossible; dedup at the sink. One documented paragraph, no code.

Ship a sample of the same-transaction pattern.

## Consequences
- (+) Co-located projections get genuine exactly-once processing - crash-safe.
- (+) The other two cases are honestly mapped to existing mechanisms / a known impossibility, not papered over.
- (=) Idempotency itself is ADR-0066, not rebuilt here.

**Versioning:** additive path + sample → minor bump on landing.
