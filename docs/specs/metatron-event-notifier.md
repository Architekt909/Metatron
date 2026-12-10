# Spec - Metatron in-process event notification

> The `IEventNotifier` surface. The *why* lives in
> [ADR-0015](../adr/0015-in-process-event-notification.md); this is the *what* and *how*. It follows the sink rules of
> ADR-0002 and composes with the catch-up pump in [metatron-catch-up-pump.md](./metatron-catch-up-pump.md).

## Model

The smallest primitive that removes polling: "the log advanced past sequence N", raised after a successful durable
append. The signal carries **only** the head sequence. Subscribers fetch events through their own `ReadFrom` cursor,
so there is no second delivery path to keep consistent.

It is **in-process only**: no signaling across processes, no network, no durable subscriptions. Metatron is an
embedded library, and the notifier plus the catch-up pump already give a projection catch-up; that is why it has no
full subscription system.

## Surface

| Member (package `Metatron`) | Contract |
| --- | --- |
| `IEventNotifier.NotifyAppended(long headSequence)` | Write paths call it after each durable append. Implementations must return quickly and never throw (the sink rule). Under concurrency, heads may arrive out of order, because notification happens after the write lock is released; treat them as a watermark that only rises. |
| `EventNotifier` (`IEventNotifier`, `IAsyncDisposable`) | The shipped implementation, built to survive hostile subscribers. `NotifyAppended` raises the watermark with a lock-free compare-and-swap and wakes one background drainer. It never blocks and never throws, even after disposal (a late signal is simply lost). The drainer delivers the **latest** head to subscribers: bursts merge into one delivery, and a lower or late head never moves the watermark back. A subscriber that throws is reported as `DegradationOccurred("EventNotifier", …)`, and delivery continues. There is one drainer, so a subscriber that blocks forever stalls *delivery*, never appends. |
| `EventNotifier.Subscribe(Action<long>)` → `IDisposable` | Registers a subscriber; disposing the result unregisters it. Callbacks run on the drainer. |
| `EventNotifier.Quiesce()` | Blocks until every head announced before the call has reached every subscriber and no callback is running. It does **not** dispose: the notifier keeps accepting notifications. It returns at once after disposal. This is the teardown-ordering primitive ([ADR-0049](../adr/0049-store-drains-notifier-on-dispose.md)): a host calls it before closing a resource its subscribers read, so a running callback never touches that resource after it is gone. `SqliteEventStore.Dispose` calls it for you (see [Teardown order](#teardown-order-the-store-drains-the-notifier-on-close)). |
| `EventNotifier.QuiesceAsync(CancellationToken)` | The asynchronous form of `Quiesce`: it completes once every head announced before the call has been delivered and no callback is running, without holding a thread while it waits. Cancelling the token ends the wait, never a delivery. `SqliteEventStore.DisposeAsync` awaits it. |

## Dispatch: a merging watermark, not synchronous callbacks

The payload is only a head watermark, so the latest value makes the earlier ones redundant. `notify(5)` then
`notify(9)` delivering only `9` misses nothing, because subscribers read from their own cursor. So the cost on the
append side is one compare-and-swap and one semaphore release: a hostile subscriber cannot touch append latency. The
notifier keeps the **maximum**, not a drop-oldest queue, because out-of-order notifications must never lose the
highest head.

## Wiring (the same on every write path)

`SqliteEventStore`, `SynchronizedEventWriter`, `DurableChannelWriter`, `ChannelEventSink` and `InMemoryEventLog`
each take an optional `IEventNotifier?` parameter. Each signals **after, and only after, a successful durable
append**, outside its locks. A failed expected-version append signals nothing; a sink write that degraded signals
nothing.

Wire **one** notifier per chain. A decorator and the store it wraps would both signal each append. The watermark
makes that harmless, but it is pointless.

**The composition** (ADR-0008 with ADR-0015): `notifier.Subscribe(_ => pump.RunToHead(projection))` keeps
projections current with no polling loop. It is tested end to end over SQLite.

## Teardown order: the store drains the notifier on close

Delivery runs on a background drainer, so a subscriber callback can still be **running** at shutdown. When that
callback reads another resource, it can outlive it. The usual case is `pump.RunToHead(projection)`, which reads the
**store**. A late callback that reads a closed store throws `ObjectDisposedException` on the drainer thread. That
surfaces as a `DegradationOccurred`, or is lost without a trace when no degradation handler is set, and the live view
stops updating without a word.

Two independent safeguards prevent this; **either one** is enough:

- **The store drains the notifier in its own `Dispose`** (ADR-0049). `SqliteEventStore.Dispose` first sets its
  closing flag (which bars new appends and maintenance writes) and stops the replication pump. Then,
  **before** it closes the connection, it calls `Quiesce()` on its notifier when that notifier is the shipped
  `EventNotifier`. `DisposeAsync` awaits `QuiesceAsync()` instead, so an async host holds no thread while a slow
  subscriber finishes. Any running or pending delivery completes against a store that is still open. An append
  announces its head after it leaves the write lock, so one still running on another thread when the close begins
  can announce after the drain; once the caller's appends have stopped, teardown
  works in either order: disposing the store *before* the notifier the caller owns is safe. The store drains the
  notifier but never disposes it; the caller owns its lifetime. A custom `IEventNotifier` has no drain hook, so the
  store cannot wait for it.
- **Disposing the notifier before the store** (the conservative order). `EventNotifier.DisposeAsync` drains every
  pending callback and *then* stops the drainer, so once it returns no callback can run.

`samples/Quickstart` uses the conservative nesting and explains both safeguards;
`samples/20-durable-replication` disposes the store first and relies on the store's drain.

## Measurements

Measured on the maintainer's machine, one harness: an append with an `EventNotifier` and a subscriber that sleeps
5 ms per delivery took **1083.6 µs**, against **1121.0 µs** with no notifier at all. The two are the same within
run-to-run noise. A hostile subscriber does not block appends, by measurement as well as by construction.

## Tests

`EventNotifierTests`:

- delivery merges bursts and only rises; heads that arrive out of order never move it back;
- a throwing subscriber is reported as a degradation and does not stop the others;
- a blocking subscriber stalls delivery but never appends;
- a notification after dispose never throws; unsubscribing stops delivery;
- each write path signals only on success (the store, plain and with an expected version; the decorator; the sink,
  including writes that degraded);
- the notifier and the pump keep a projection current over SQLite with no polling;
- a CsCheck property: for any append count, hostile subscribers never affect durability.
