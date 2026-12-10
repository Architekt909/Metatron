# ADR-0008 - Metatron: catch-up pump + checkpoint store

**Status:** Accepted
**Date:** 2026-06-11
**Builds on:** ADR-0001 (foundation scope), ADR-0005 (bounded reads - `ReadFrom(afterSequence, limit)` is the read this pump pages on). Roadmap Tier 1 #1.

## Context
Every consumer that maintains projections needs the same loop: read events past the projection's
last-seen position, apply them, remember how far it got, and resume from there after a restart -
instead of refolding the whole log. Today each consumer hand-rolls it:
- One consumer built the clean version: a `CatchUpPump` (bounded pages via `ReadFrom`, checkpoint
  persistence, fault-safe resume) plus an `ICheckpointStore` port with a `SqliteCheckpointStore`
  adapter persisting `(ProjectionName, Position)` rows.
- Another consumer rebuilds projections inline on every startup - no checkpoints, full refold.
- A third consumer does a manual startup loop - no checkpoints, no paging.

Three consumers, three implementations of one generic loop. By the foundation litmus (describable
with only events/log/replay/ports nouns) this is Metatron's job. It is also the industry's #2
chronic complaint (projection rebuild burden) - a credible event-sourcing library ships this.

## Decision
- Add an **`ICheckpointStore`** port to the core: persist and retrieve a position per projection
  name (shape per spec when the slice starts; the `(name, position)` pair is the model).
- Add a **`CatchUpPump`** to the core: given an `IEventLog`, an `IProjection`, and an
  `ICheckpointStore`, page forward from the checkpoint via bounded `ReadFrom`, apply, persist the
  checkpoint per page, and stop at the head. Resumable after any crash; memory-bounded by page size.
- Ship **`SqliteCheckpointStore`** in `Metatron.Sqlite` (same encrypted DB, own table, new tracked
  migration) and **`InMemoryCheckpointStore`** in `Metatron.Testing` (identical semantics).
- Extraction, not invention: a consumer's working implementation is the reference; behavior is
  proven there first, generalized second.

**Versioning:** additive API → minor bump on landing. Consumers migrate at their leisure; the
consumer that built it deletes its local copy, the others gain checkpointed resume for free.

## Consequences
- (+) Three consumers stop maintaining divergent copies of the same loop; future consumers get
  resume-after-restart out of the box.
- (+) Startup cost stops growing with log length for checkpointed projections (pairs with
  ADR-0007 snapshots for the full acceleration story).
- (+) For the eventual open-source audience, "projections that resume" is table stakes - this
  closes a visible gap.
- (−) One more tracked SQLite migration (checkpoint table); a consumer's hand-tracked migration
  count must be bumped (that fragility is itself addressed by ADR-0011's removal of that sidecar).
- (−) `Metatron` core grows two types; both pass the no-product-noun litmus.
