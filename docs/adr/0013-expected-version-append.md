# ADR-0013 - Metatron: expected-version (optimistic concurrency) append

**Status:** Accepted
**Date:** 2026-06-11
**Builds on:** ADR-0005 (per-stream reads - establishes the stream as a first-class scope),
ADR-0006 (whose spec explicitly deferred "per-aggregate expected-version"). Roadmap Tier 2 #6.

## Context
Optimistic concurrency is the standard guard against two writers silently interleaving into one
stream: "append this event only if the stream is still at version N; otherwise fail and let me
retry on fresh state." Every credible event-sourcing library has it (Marten, Kurrent, Eventuous,
Equinox treat it as foundational), it was already flagged as deferred in the 0.3.0 slice, and the
first consumer with two concurrent writers to one stream will need it. Without it, Metatron's
answer to write conflicts is "serialize everything" (ADR-0006), which is correct but coarse.

This is litmus-clean: stream version is a log concept, not a domain concept.

## Decision
- Define **stream version** = the count of events in a stream (equivalently, the position of its
  last event within the stream). Exposed via a cheap read (shape at spec time; the
  `ix_events_stream` index serves it).
- Add an additive append overload: **`Append(EventData data, long expectedStreamVersion)`** -
  atomically verify-and-append; on mismatch throw a dedicated **`ConcurrencyException`** carrying
  expected vs. actual. A sentinel for "expect no stream yet" (first write wins) is included.
- Plain `Append(EventData)` keeps today's last-write-wins semantics - expected-version is opt-in
  per call, zero cost to existing consumers.
- Implemented atomically in `SqliteEventStore` (single transaction: version check + insert) and
  with identical semantics in `InMemoryEventLog`; `SynchronizedEventWriter`/`ChannelEventSink`
  interaction defined at spec time (the sink's never-throws contract means expected-version is a
  *writer* feature, not a sink feature).
- Property test: under concurrent contention, exactly one of N conflicting appends at the same
  expected version succeeds.

**Versioning:** additive API → minor bump on landing.

## Consequences
- (+) Closes the most-noticed table-stakes gap for any event-sourcing practitioner evaluating an
  open-sourced Metatron.
- (+) Gives consumers a finer tool than global serialization where contention is per-stream.
- (−) This is as aggregate-adjacent as Metatron gets (roadmap NOTs): no aggregate base class, no
  retry policy, no command pipeline - consumers own retry-on-conflict.
- (−) The atomic check-and-insert constrains the append SQL; it must land with append-path
  measurements proving parity (hot-path rule).
