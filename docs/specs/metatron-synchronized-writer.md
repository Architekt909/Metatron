# Spec - `SynchronizedEventWriter` (the serialized synchronous writer)

> The *why* lives in [ADR-0006](../adr/0006-synchronized-event-writer.md); this is the *what* and *how*. The writer
> shipped in Metatron 0.3.0 as an additive change to the `Metatron` package. How it compares with the other writers is
> in [metatron-event-log.md](./metatron-event-log.md#writer-modes-which-writer-to-use).

## What it is

`SynchronizedEventWriter` (package `Metatron`) is a decorator over any `IEventWriter`. Every append runs under one
private `System.Threading.Lock`, so concurrent callers can share one writer that is not thread-safe. The core rules
hold: no wall clock, no `Guid`, no I/O.

Use it when all three are true:

- several threads append at once;
- they share one consumer-owned writer that is not thread-safe;
- each caller must see an append failure at once, as an exception.

`SqliteEventStore` does not need it: the store serializes its own appends (ADR-0012).

## Contract

| Member | Contract |
| --- | --- |
| `SynchronizedEventWriter(IEventWriter inner, IEventNotifier? notifier = null)` | A null `inner` throws `ArgumentNullException`. |
| `Append(EventData)` | Runs the inner append under the lock and returns its envelope. An exception from the inner writer propagates unchanged. The writer never swallows it, unlike `ChannelEventSink`, which reports a failure as a degradation. |
| `Append(EventData, long expectedStreamVersion)` | The same, under the same lock. A `ConcurrencyException` propagates like any other failure. |
| `Append(IReadOnlyList<EventData>)` | The whole batch runs under one hold of the lock. |

- **Notification.** With a `notifier`, each successful append signals its head after the lock is released, so
  dispatch never lengthens the serialized section. A batch signals once, for its last event; an empty batch signals
  nothing; a failed append signals nothing. Wire a notifier here or on the inner writer, not both, or each append
  signals twice.
- **Not reentrant.** An inner writer that calls back into the same decorator from the locked thread deadlocks.
- **No speed-up.** Appends run one at a time, so throughput is the inner writer's.

## Scope: one writer resource

The decorator serializes exactly one writer. Take a consumer that appends to the log and updates a sidecar table (for
example, a correlation table) in one critical section. Wrapping only the store leaves the sidecar update outside the
lock. That consumer keeps its own lock over both resources; this decorator does not make a multi-resource change
atomic.

## Tests

`SynchronizedEventWriterTests` (in `tests/Metatron.Tests`):

- concurrent appends through a deliberately not-thread-safe inner writer produce a complete log with contiguous
  sequences;
- single-threaded behavior is an unchanged pass-through;
- an inner exception propagates, and the lock is released after it, so later appends succeed;
- a CsCheck property: any thread count yields a complete, contiguous log.

`SynchronizedEventWriterNotifyTests` covers the notification rules for expected-version appends and batches.
