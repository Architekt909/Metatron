# ADR-0005 - Metatron: add stream + bounded reads to IEventLog (0.2.0)

**Status:** Accepted
**Date:** 2026-06-02
**Builds on:** ADR-0001 (foundation scope; opaque kind/payload), the KER-1/KER-2 log + replay.

## Context
`IEventLog` today exposes only `LastSequence` and `ReadFrom(afterSequence = 0)` (full ascending scan). The
first external consumer to adopt Metatron needs two reads Metatron doesn't have:
- **`ReadStream(streamId)`** - all events for one stream, in order (one entity's history per stream).
- **`ReadLatest(count)`** - a *bounded* tail read (the most-recent activity; a naive `ReadFrom` full-scan
  would regress it).

Both are **domain-agnostic** - any event-sourced consumer wants stream reads and a bounded tail. By the
foundation litmus (describe it with only events/log/replay, no product noun) they belong in Metatron, not
shimmed consumer-side. This is the **first consumer-driven Metatron change** - the intended "flag it, then
change Metatron" loop working as designed. (The KER-2 spec already noted a bounded read as a deferred
optimization.)

## Decision
Extend `IEventLog` with:
- `ReadStream(string streamId, long afterSequence = 0)` → events for that stream, ascending. Backed by the
  existing `ix_events_stream(stream_id, sequence)` index in `SqliteEventStore` (efficient, no scan).
- `ReadLatest(int count)` → the last `count` events by sequence (query `ORDER BY sequence DESC LIMIT count`,
  returned ascending). A genuinely **bounded** read, not a scan-and-take.
- (optional, if cheap) a bounded overload `ReadFrom(long afterSequence, int limit)`.

Implement in **both** `Metatron.Sqlite.SqliteEventStore` and `Metatron.Testing.InMemoryEventLog` (same
semantics - they must stay swappable). If any external type implements `IEventLog` directly, add the new
members as **default interface methods** to avoid breaking implementers; verify whether any exist (only
Metatron's own two implementations are known). Cover with unit + property + replay tests (stream-scoped
read ordering; `ReadLatest` boundedness; parity between the SQLite and in-memory implementations).

**Versioning:** additive API → **minor bump, 0.1.0 → 0.2.0.** Existing consumers call `IEventLog`,
don't implement it, so they're unaffected. Publish 0.2.0 to the private feed.

> **Corrected 2026-09-27 - see ADR-0091.** The private feed was the only distribution when this was written. A
> public release publishes to **nuget.org**; the versioning rule above is unaffected by which feed receives it.

## Consequences
- (+) The consumer adopts without shimming reads consumer-side or regressing its bounded tail read.
- (+) Stream + bounded reads are now first-class for every future consumer; Metatron stays the single
  foundation.
- (+) Validates the consumer-driven-change loop end to end (a consumer flags a need → Metatron gains it →
  the consumer pins).
- (−) `IEventLog` grows; kept minimal and domain-agnostic. Default interface methods avoid breaking any
  implementer if one exists.
- (−) Other consumers can stay on 0.1.0 or bump to 0.2.0 at their leisure (additive; nothing forces it).
