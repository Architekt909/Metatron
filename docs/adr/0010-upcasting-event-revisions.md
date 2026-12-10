# ADR-0010 - Metatron: upcasting / event-revision support in the kind registry

**Status:** Accepted
**Date:** 2026-06-11
**Builds on:** ADR-0001 (a published `kind` is forever), ADR-0002 (stable-kind registry,
`RawUnknownEvent`). Roadmap Tier 1 #3.

## Context
Event shapes evolve; history doesn't. When a payload needs a new field, old events stay as written
\- the standard solution is an **upcaster**: a converter that upgrades old-shape payloads to the
current shape as they are read, chainable across multiple revisions. Industry-wide this is the #1
event-sourcing pain point, and our consumers are already living it:
- One consumer built a full system from scratch: `RegisterCurrent<T>` (write path),
  `RegisterRevision<T>` (historical deserialization target), `RegisterUpcaster<TFrom,TTo>`
  (chained evolution).
- Another consumer is improvising with kind-suffix versioning (a base kind plus a suffixed variant
  as distinct kinds) plus the envelope's `SchemaVersion`.

Both approaches honor the permanent rule (never rename a published kind; version via suffix), but
the *mechanism* - revision registration, upcaster chains, fixture-style regression tests proving
old payloads still read - is generic and duplicated. Metatron owning the mechanism while
consumers own the payload shapes is exactly the ADR-0001 split, and it is how a kind stays
*usable* forever, not just *parseable* forever.

## Decision
- Extend **`EventKindRegistry`/`EventSerializer`** with revision support: register the current
  type for a kind, register historical revision types, and register upcaster functions that are
  chained automatically (oldest shape → … → current) on deserialization. A consumer's working
  design is the reference.
- Semantics fixed in the spec when the slice starts; non-negotiables now: a kind with no
  registered revisions behaves exactly as today (zero-cost for non-evolving consumers); unknown
  kinds still fall back to `RawUnknownEvent`; upcasting happens on read only - stored payloads are
  never rewritten by this mechanism (rewrites stay behind the ADR-0007 maintenance door).
- Ship a **fixture-test helper** in `Metatron.Testing`: assert that a committed corpus of
  old-shape payloads deserializes through the chain to the expected current shapes - the
  regression net that makes evolution safe.

**Versioning:** additive API → minor bump on landing. The consumer that built its own registry
deletes it; another consumer can adopt revisions for its suffixed kinds at its leisure.

## Consequences
- (+) The single most-complained-about gap in event-sourcing tooling, solved once, with tests.
- (+) Strengthens the permanent kind contract: evolution has a paved road, so nobody is tempted to
  rename a kind.
- (−) The registry grows real logic (chain resolution, revision dispatch); it must stay
  deterministic - replay through upcasters is part of the oracle surface from day one.
- (−) Consumer payload shapes still can't be validated by Metatron (payloads stay opaque); the
  fixture helper is the consumer's tool for that, not a kernel guarantee.
