# ADR-0073 - Metatron: async durable append on the per-op store

**Status:** Accepted
**Shipped:** 0.34.0 - also implemented on `InMemoryEventLog` (the in-memory double) so the two stores keep the
ADR-0001 swap-parity (both ship `IAsyncEventWriter`); a consumer can unit-test its `AppendAsync` code against
the double and swap in the real store.
**Date:** 2026-06-19
**Builds on:** ADR-0058 (async writer/read surface), ADR-0012 (in-process single-writer
contract), ADR-0032 (cross-process-safe append). Closes a gap in ADR-0058.

## Context
ADR-0058 added an async durable-throws append, but shipped `AppendAsync` only on
`IAsyncEventWriter`, implemented solely by `DurableChannelWriter` - a long-lived in-process
single writer that caches the chain head in memory for the process lifetime. The per-op
`SqliteEventStore` implements `IEventWriter` (sync write) and `IAsyncEventLog` (async reads)
but NOT async write.

ADR-0058's Context names [internal project] as the motivating async host. [internal project] is multi-process by
design (hook process + MCP server + CLI all append one Book) and coordinates writers with a
cross-process exclusive lock + a fresh store opened under that lock, so every write reads the
real chain head from disk. A long-lived cached-head writer is precisely the shape that re-forks
the chain across processes (the seq-66 incident): a cached head goes stale the instant another
process appends. So the one consumer ADR-0058 was built for cannot use the only surface that
carries the feature. The async append built for [internal project] is unusable by [internal project].

## Decision
Implement `IAsyncEventWriter` on `SqliteEventStore` - a genuine single-write async durable
append on the store's own connection (await the durable write; throw on failure; same sequence
assignment and chain-head read as the sync `Append`). This makes the safe per-operation form
available: open a fresh store under the consumer's cross-process lock → `await
store.AppendAsync(...)` → dispose. `DurableChannelWriter` is unchanged and remains the
batched/streaming async writer for true single-writer-process hosts.

The per-op `AppendAsync` reads the chain head from its own fresh connection per call (no cached
long-lived head), so it is safe under an external cross-process lock - exactly as the sync
per-op `Append` is today.

## Consequences
- (+) Async hosts that are multi-process (or that open fresh-store-per-op under an external
  lock) get an awaitable durable append without the long-lived channel writer.
- (+) Closes the ADR-0058 gap; the per-op store now offers sync write, async write, and async
  reads symmetrically.
- (=) `DurableChannelWriter` stays the right tool for single-writer-process hosts; this does
  NOT make the channel writer safe for multi-process Books - that remains a consumer-side
  cross-process-lock responsibility (ADR-0012 / ADR-0032), not a Metatron guarantee.
- (=) No change to the in-process single-writer contract; cross-process coordination remains
  the consumer's job.

**Versioning:** additive (`SqliteEventStore` gains `IAsyncEventWriter`) → minor bump.
