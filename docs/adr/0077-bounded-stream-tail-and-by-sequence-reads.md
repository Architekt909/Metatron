# ADR-0077 - Metatron: bounded stream-scoped tail read + by-sequence point lookup

**Status:** Accepted
**Date:** 2026-06-21
**Builds on:** ADR-0001/0005 (read ports), ADR-0057 (correlation/causation read ports + `ReadById`). [internal project] cross-model audit §D, finding §C.

## Context
There was no primitive for "the newest N events of **one** stream". `ReadLatest(count)` is bounded and descending but **global**: narrowing it to a stream is wrong when other streams are busier, because the newest N *global* rows may hold few or none of the target stream's. `ReadStream(streamId)` is stream-scoped but **unbounded and ascending**, so `.Reverse().Take(N)` materializes the whole stream - O(N) memory and time per call, with a real OOM ceiling on a single ever-growing stream. Separately, fetching one event by its global position forced `ReadStream(streamId).FirstOrDefault(e => e.Sequence == seq)` - another O(N) scan - because `ReadById` keys on the opaque `Id`, not the `Sequence`. (Origin: [internal project]'s `MetatronFreezeFrameRecorder`, which lists newest freeze-frames and point-looks-up by sequence.)

## Decision
Add two read ports, in the same category as `ReadStream` / `ReadLatest` / `ReadById` - **not** a query DSL:

- **`ReadStreamLatest(string streamId, int count)`** - up to the newest `count` events of one stream, returned **ascending** (oldest-first), cost O(`count`). Served by the existing `ix_events_stream(stream_id, sequence)` index as a **backward index-range scan** (`WHERE stream_id = … ORDER BY sequence DESC LIMIT count`, then reversed in memory) - **no new index, no migration**.
- **`ReadBySequence(long sequence)`** - the single event at a global position, or `null` - an **O(1) seek on the `sequence` `INTEGER PRIMARY KEY`** (a rowid alias); the by-position twin of `ReadById`'s by-id seek.

Both ship as **default interface methods** on `IEventLog` (a delegating fallback so external implementors keep compiling) and are **overridden efficiently** in both shipped stores (`SqliteEventStore`, `InMemoryEventLog`). Contract decisions resolved toward read-port consistency (owner call):

- **Ascending order** - matches every other read, including `ReadLatest`. The port-wide invariant "events are returned in ascending `Sequence` order" stays intact; a caller wanting newest-first reverses the (bounded) result at the call site.
- **`count <= 0` → empty list** - matches `ReadLatest` / `ReadFrom`, and dodges SQLite's "negative `LIMIT` = unbounded" footgun (no throw, no clamp).
- **Sync-only** - matches `ReadLatest` and `ReadById`. The async port (`IAsyncEventLog`) is `IAsyncEnumerable` for **unbounded** streaming; a bounded tail / point read has nothing to stream.

These are reads: the tamper-evident chain and head anchor are untouched - no verification added or removed, matching `ReadStream`.

## Consequences
- (+) "Newest N of one stream" and "the event at sequence S" become direct, index-served lookups - the O(N) full-stream materialization and its OOM ceiling are gone.
- (+) **Zero schema change**: both queries are served by indexes that already exist (`ix_events_stream`; the `sequence` primary key), confirmed by an `EXPLAIN QUERY PLAN` test (no full table scan, no temp-b-tree sort).
- (+) Non-breaking - default interface methods mean external `IEventLog` implementors compile unchanged.
- (=) The default fallbacks are O(stream)/bounded (correct, not O(`count`)/O(1)); only the in-tree stores get the efficient path, as documented on the members.
- (=) Read ports only, deliberately **not** a query language - the ADR-0001 NOTs list is untouched.

**Versioning:** additive API via default interface methods, no migration → minor bump on landing (0.38.0).
