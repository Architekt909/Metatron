# ADR-0082 - Metatron: asynchronous store close (IAsyncDisposable)

**Status:** Accepted
**Date:** 2026-07-14
**Relates to:** ADR-0029 (durable physical replication), ADR-0043 (no append past the final replication flush),
ADR-0049 (store drains the notifier on dispose), ADR-0038 (zero key material on dispose), ADR-0073 (async durable
append), ADR-0058 (async writer / read surface).

## Context
Closing a `SqliteEventStore` that has a replication sink configured runs the `WalReplicationPump`'s FINAL FLUSH -
it ships the last `-wal` frames so replication is durable up to the moment of close (ADR-0029 / ADR-0043). Until
now the only close path was the synchronous `IDisposable.Dispose`, which performs that flush by BLOCKING the
calling thread: `_loop.GetAwaiter().GetResult()`. That is a *sync-over-async* wait - a thread parked on
asynchronous work.

The flush is not unbounded (the pump self-caps its retries via `MaxShipAttempts`, ~1.5 s against a faulting sink),
so this is not an infinite hang. But for a healthy REMOTE sink (e.g. a blob store) the final flush is a real
network round-trip, and blocking a thread-pool thread on it is exactly the sync-over-async pattern that, under a
saturated pool, contributes to ThreadPool STARVATION - the same failure class the GH #39 test flake exhibited, but
here in SHIPPED code: an async host that has fanned out enough concurrent work could see closing a store block a
pool thread it cannot spare.

Two fixes were considered:
- **Bound the synchronous wait** (give up after N seconds). Rejected: if the flush has not finished, close would
  return having NOT replicated the final frames - trading away the "durable up to dispose" guarantee for liveness.
  For a durability foundation that guarantee is the whole point; silently dropping the tail on a slow sink is
  unacceptable.
- **Add an asynchronous close** that AWAITS the flush instead of blocking. Chosen.

## Decision
`SqliteEventStore` and its internal `WalReplicationPump` implement **`IAsyncDisposable`** alongside `IDisposable`.
`DisposeAsync` performs the identical teardown as `Dispose` - stop appends under the write gate (ADR-0043 M-55),
final-flush the pump durably (ADR-0029), drain the notifier (ADR-0049), close the connection, zero key material
(ADR-0038) - in the identical ORDER, differing in ONE respect: the pump's final flush is **awaited**
(`await _loop`) rather than blocked on (`_loop.GetAwaiter().GetResult()`). An `await using` host therefore closes a
store WITHOUT parking a pool thread on the flush, while getting the SAME durability guarantee (the flush still
completes before close returns - awaiting a task and blocking on it have identical completion semantics).

- **The synchronous `Dispose` is unchanged** - `using` callers keep today's exact behavior (blocking final flush).
  It is deliberately NOT bounded; the durability guarantee is preserved on both paths.
- **Both paths are mutually idempotent.** The store's existing `_closing` / `_disposed` guards already make a second
  close (in either order - sync-then-async or async-then-sync) a no-op; the pump gains a matching `_closed` guard so
  it can never double-flush or touch a disposed wake handle.
- **No wire / format change.** Nothing about the log, the replicated bytes, serialization, or any golden changes -
  this is purely how the store's *close* is scheduled. It is an additive public-API surface change (the store now
  advertises `IAsyncDisposable`), versioned as a minor bump on the 0.x line.

## Consequences
- (+) An async host can `await using` a replicated store (or call `await store.DisposeAsync()`) and never block a
  pool thread on the final replication flush - removing a real ThreadPool-starvation vector from shipped code.
- (+) The durability contract is untouched: both close paths complete the final flush before returning.
- (+) `using` code keeps working verbatim; adoption of the async path is opt-in.
- (−) A type that implements both `IDisposable` and `IAsyncDisposable` invites the "which did the caller use?"
  question; the guards make either (or both) safe, and the guidance is simply: prefer `await using` in async code.
- **Verification:** a regression test proves `await using` a replicated store final-flushes durably (append → async
  close → wipe disk → restore → all events present, chain valid), and that a second close across the sync / async
  paths is a safe no-op. The public-API golden for `Metatron.Sqlite` is re-baselined to record the added surface.
