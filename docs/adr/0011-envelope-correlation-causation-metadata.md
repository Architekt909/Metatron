# ADR-0011 - Metatron: CorrelationId / CausationId (+ opaque metadata) on the envelope

**Status:** Accepted
**Date:** 2026-06-11
**Builds on:** ADR-0001 (opaque payloads; domain-agnostic envelope), ADR-0007 (tracked schema
migrations). Roadmap Tier 1 #4.

## Context
`EventEnvelope` today carries Id, Sequence, OccurredAt, StreamId, Kind, Payload, SchemaVersion -
and nothing that answers "what caused this event?". Standard event-sourcing practice stamps each
event with a **CorrelationId** (which originating request/run/session does this belong to) and a
**CausationId** (which prior event directly triggered it). Every mainstream library carries them;
for agent tooling they are the product ("trace everything this agent run caused").

The cost of the gap is concrete: a consumer built a sidecar table to store
exactly these two IDs - which forced extra writer scaffolding and hand-tracked
"Metatron migration count" wiring that must be manually bumped whenever Metatron adds a
migration. That is the most fragile scaffolding in any consumer, and it exists only because the
envelope lacks two nullable strings. The fields are fully domain-agnostic (they are opaque IDs to
Metatron, same status as `StreamId`).

## Decision
- Add to `EventData`/`EventEnvelope`: **`CorrelationId`** (nullable string), **`CausationId`**
  (nullable string), and - decided at spec time - an optional opaque **`Metadata`** JSON string
  for consumer-owned envelope-level annotations Metatron never inspects (the same opacity
  contract as `Payload`).
- New tracked SQLite migration adding nullable columns; existing rows read back with null metadata
  (fully backward-compatible). `InMemoryEventLog` mirrors the semantics.
- Metatron assigns nothing and validates nothing here: the consumer supplies the IDs (or
  doesn't). No flow-tracking, no ambient context magic - that is consumer wiring.
- NDJSON trace and serializer round-trip the new fields; replay oracle covers them.

**Versioning:** fields are nullable/optional so existing `EventData` construction compiles
unchanged where possible; if the record shape forces a source-breaking change, the 0.x line
permits it with a minor bump (ADR-0003 versioning stance). Decided at spec time.

## Consequences
- (+) A consumer deletes its sidecar table, extra writer scaffolding, and hand-tracked migration
  count - its most error-prone code.
- (+) Causality queries ("everything correlated to run X") become possible against the envelope;
  an index on CorrelationId is considered at spec time (index-served reads rule).
- (+) Table stakes closed for the open-source audience; the agent-audit story gets its backbone.
- (−) Envelope grows; each field must remain meaningless to Metatron (opaque IDs only) or the
  domain-agnosticism rule erodes.
- (−) Wider rows; nullable columns keep the cost near zero for consumers that don't use them.
