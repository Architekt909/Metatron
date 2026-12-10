# ADR-0049 - Metatron: the store drains the notifier on dispose (refines ADR-0015)

**Status:** Accepted
**Date:** 2026-06-17
**Refines:** ADR-0015 (in-process notification). Additive: a new `EventNotifier.Quiesce()` member and a call
to it in `SqliteEventStore.Dispose`. No change to delivery semantics or the append path. Release-hardening
cross-model audit finding **M-58**.

## Context
The notifier delivers head watermarks on a background drainer (ADR-0015). The canonical composition is
`notifier.Subscribe(_ => pump.RunToHead(projection))`, where the subscriber callback READS the store. Because
delivery is asynchronous, a callback can be in flight at shutdown.

If the consumer disposed the **store before the notifier**, a late callback could read the just-closed store
and throw `ObjectDisposedException` on the drainer thread - which the notifier catches and reports as a
`DegradationOccurred` (swallowed silently if no degradation handler is wired). The visible effect is a live
view that quietly stops updating / loses its last update. The safe order (notifier first) was a HIDDEN
teardown contract: documented in the quickstart, but easy to get wrong, and sample 20 modeled the opposite
order. M-58 (4/6 sources) flagged both the hidden contract and the sample inconsistency.

## Decision
Make teardown **order-robust** by having the store drain the notifier itself, and fix/document the samples.

1. **New `EventNotifier.Quiesce()`** - blocks until every head announced before the call has been delivered to
   all subscribers AND no subscriber callback is in flight, WITHOUT disposing the notifier (it keeps accepting
   notifications afterward). Returns immediately once the notifier is disposed. Implemented with a
   `_delivering` flag bracketing the drainer's callback loop and a `_passComplete` event the drainer pulses at
   the end of each wake cycle, so `Quiesce` waits without busy-spinning. It drains only what was announced
   *before* the call - it is not a barrier against concurrent new notifications.

2. **`SqliteEventStore.Dispose` calls `(_notifier as EventNotifier)?.Quiesce()`** after it sets `_closing`
   (barring new appends, so no new head can be announced - ADR-0032/M-55) and disposes the replication pump,
   but BEFORE it closes the connection. So any in-flight/pending delivery finishes against a still-open store;
   a late callback can never touch a disposed store. The store does NOT dispose the notifier - the caller owns
   its lifetime; it only drains it. The store already special-cases `EventNotifier` for the replication pump,
   so the cast is consistent with the existing design.

3. **Samples:** the quickstart already modeled the conservative order; its comment now documents both
   safeguards. Sample 20 disposes the store first and now documents that it relies on the store's drain.

A custom `IEventNotifier` (not the shipped `EventNotifier`) has no drain hook, so it keeps the prior
best-effort behavior - its callbacks must already tolerate a closing store, per the `IEventNotifier` contract.

## Honest scope
- Quiesce + the closing flag together are what make this sound: `_closing` is set first, so no NEW append can
  announce a head while/after the drain; then the drain is final. Quiesce alone (without a stopped source)
  would not be a barrier against a concurrent appender.
- A subscriber that blocks FOREVER stalls the drainer, so `Quiesce` would wait for it - the same documented
  liveness contract the drainer already has. This is not a new failure mode.
- This is an in-process safeguard. It does not change the notifier's coalescing/never-throw delivery, nor the
  append path.

## Executable proof
`tests/Metatron.Tests/DisposalOrderTests.cs`:
- `Disposing_the_store_before_the_notifier_does_not_let_a_callback_read_a_disposed_store` - the UNSAFE order:
  a subscriber that reads the store in a loop is held in flight while the store is disposed. Pre-fix the read
  raced the close and produced a `DegradationOccurred`; post-fix the store drains the in-flight callback first,
  so every read runs against an open store and there is no degradation. (Verified to FAIL with the
  `Quiesce()` call removed.)
- `Quiesce_drains_pending_delivery_without_disposing_the_notifier` - Quiesce blocks until the announced head
  is delivered and the notifier still delivers afterward (it is a drain, not a dispose).
- `Quiesce_on_an_idle_notifier_returns_immediately` - nothing announced ⇒ no block.
- `Disposing_the_store_with_a_custom_notifier_still_closes_cleanly` - a non-`EventNotifier` notifier has no
  drain hook and the store still disposes cleanly.

The existing `EventNotifierTests` (coalescing, out-of-order, hostile/blocking subscribers, notify-after-dispose,
the notifier+pump composition), the replication/disposal-race suites, and samples 20 + quickstart (run
end-to-end) stay green.

## Consequences
- (+) Teardown is order-robust: disposing the store before the caller-owned notifier no longer silently kills
  the live view. The hidden teardown contract becomes a safety net.
- (+) `Quiesce` is a reusable drain primitive a host can call before closing any resource its notifier
  subscribers read.
- (+) The append/delivery hot paths are unchanged; the drainer gains one volatile flag set/clear and one event
  pulse per wake cycle - negligible.
- (−) One new public member on `EventNotifier` (the public-API golden gains the one `Quiesce()` line). The
  store now blocks briefly on dispose for an in-flight delivery to finish - bounded by the subscriber's own
  callback duration, the same bound the conservative notifier-first order already implied.

**Versioning:** additive public API → MINOR bump on the next release-hardening publish (deferred to the owner's
batch publish; this commit does not bump or publish).
