# ADR-0006 - Metatron: SynchronizedEventWriter (complete the writer trio) (0.3.0)

**Status:** Accepted (the clock/id-centralization rejection in "Not in scope" below is **superseded in part by ADR-0024**)
**Date:** 2026-06-02
**Builds on:** ADR-0001 (foundation scope), ADR-0002 (sink discipline / `ChannelEventSink`), the KER-1 log.

## Context
Metatron ships two writer modes:
- **Raw single-writer** - `SqliteEventStore : IEventWriter` (synchronous, may-throw, but a single long-lived,
  **not-thread-safe** connection; the caller must guarantee one writer at a time).
- **Async fire-and-forget** - `ChannelEventSink : IEventSink` (non-blocking, never-throws, drains on a
  background writer; built for a consumer's high-throughput capture hot path).

The **middle** mode was missing: **synchronous, serialized, throws-on-failure** - i.e. let concurrent
callers append through the not-thread-safe store safely, while keeping the synchronous "append failed → I
need to know now" contract. When a consumer adopted Metatron, it had multiple concurrent writers over the
single connection, so it **hand-rolled** a process-wide `lock` in its adapter. By the foundation litmus
(describe it with only events/log, no product noun) that lock is domain-agnostic - it belongs in Metatron,
and the next consumer would otherwise hand-roll it again. This is the **second consumer-driven foundation
addition** (after ADR-0005 stream reads) - the flag-it loop working.

## Decision
Add **`SynchronizedEventWriter : IEventWriter`** to **`Metatron` core** (pure - no banned APIs, so it lives
in core, **no new package**). It wraps an inner `IEventWriter` and serializes `Append` under a single lock,
preserving the synchronous, may-throw contract (exceptions from the inner writer propagate - it does not
swallow like the async sink). This completes the writer trio: **raw / sync-serialized / async**, each with a
documented "when to use."

**Scope (documented on the type):** `SynchronizedEventWriter` serializes one writer resource. A consumer
that must atomically guard the store **plus a sidecar** keeps its own combined lock - the decorator covers
the common single-resource case, not multi-resource transactions. So this helps new single-resource
consumers; **a consumer with its own multi-resource lock keeps it** and is not retrofitted.

**Not in scope / deliberately rejected:** centralizing production `IClock`/`IIdGenerator` implementations.
They are ~3 lines each, can't live in core (banned APIs), and would force a 4th package for no real gain.
Consumers hand-roll them (or copy).

**Versioning:** additive API in an existing package → **0.2.0 → 0.3.0.** No new package; ADR-0004's
packageSourceMapping list is unchanged. No consumer is forced to bump (existing consumers unaffected; a
consumer pins 0.3.0 when it adopts the new type).

## Consequences
- (+) Any future concurrent-write consumer gets safe serialized append for free - no hand-rolled lock.
- (+) Metatron's writer story is complete and explicit (three named modes), not folklore-in-a-consumer.
- (+) The "single not-thread-safe connection needs serialization" invariant becomes a named, documented type.
- (−) A consumer whose lock guards two resources is not simplified by this; the win is forward-looking.
- (−) One more public type in core (kept minimal, pure, single-purpose).
