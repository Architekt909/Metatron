# ADR-0058 - Metatron: async durable-throws writer + async reads

**Status:** Accepted
**Date:** 2026-06-18
**Builds on:** ADR-0002 (`ChannelEventSink`), ADR-0006 (writer trio), ADR-0012 (thread-safe store). Round 2 finding **B-08**.

## Context
The writer trio has no **async + durable + throws** mode. An async host ([internal project] is an MCP server, async top to bottom) that needs an awaitable append which *surfaces failure* has only two bad options: call sync `Append` and block a thread-pool thread through the fsync (sync-over-async starvation), or use `ChannelEventSink`, which is fire-and-forget and never-throws (can silently drop). Neither is acceptable for a flight recorder.

## Decision
Add a fourth mode: **`AppendAsync`** returning a `Task` that completes when the event is **durably written** and faults on failure. Implement it as genuine async, not `Task.Run` fakery - enqueue to the single background writer (the `ChannelEventSink` mechanism) and complete a per-append `TaskCompletionSource` when the row is durable; the blocking fsync runs on the one writer thread, not a pool thread. Add `IAsyncEnumerable`-based async reads (`ReadFromAsync` / `ReadStreamAsync`) for streaming large folds without blocking. **Keep the synchronous API** (games, the deterministic replay oracle, single-writer paths). Additive overloads; sync stays.
- Determinism is preserved: the single writer still assigns sequence in drain order, so the replay oracle is unaffected.
- Driver approach (lean on `Microsoft.Data.Sqlite` async, largely sync-over-async, vs the channel-completion route) confirmed at spec time; channel-completion is the safe default.

## Consequences
- (+) Async hosts (MCP, web, agent runtimes) get an awaitable durable append and non-blocking streaming reads.
- (+) No fake async; no thread-pool starvation; ordering/determinism intact.
- (−) Two surfaces (sync + async) to keep in parity; covered by tests.
- (=) Shares the bounded-read plumbing with ADR-0060.

**Versioning:** additive API → minor bump on landing.
