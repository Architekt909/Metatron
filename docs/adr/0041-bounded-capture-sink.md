# ADR-0041 - Metatron: the capture sink is bounded and best-effort (supersedes ADR-0002 §3's unbounded/lossless)

**Status:** Accepted
**Date:** 2026-06-17
**Supersedes:** ADR-0002 §3 ("Sink discipline") *in part* - specifically its "single **unbounded** channel …
(lossless, ordered, per-event flush)" wording. The non-blocking / never-throws / degrade-not-crash contract
of ADR-0002 §3 stands unchanged. Release-hardening cross-model audit finding **M-01**.

## Context
ADR-0002 §3 specified the hot-path capture sink (`ChannelEventSink`, `IEventSink`) as a single **unbounded**
channel drained by one background writer, described as "lossless". Two problems surfaced in the cross-model
audit (M-01):
- **Unbounded = an OOM footgun.** A producer that outruns the durable writer (a slow disk, an `fsync`-heavy
  `synchronous=FULL` store, a stalled WAL) grows the in-memory queue without limit until the process is
  killed - the opposite of "robust" for a system-of-record sidecar.
- **"Lossless" was an overclaim.** The drain already drops an event on a writer failure (reporting a
  `DegradationOccurred` and continuing). So the sink was never lossless; the XML docs on `IEventSink` /
  `ChannelEventSink` said otherwise, inviting consumers to rely on a guarantee that did not exist.

## Decision
1. **The channel is BOUNDED** (`ChannelEventSink.DefaultCapacity` = 65,536 by default; configurable via a new
   optional `capacity` constructor parameter). The bound absorbs a transient durable-write stall without
   dropping, while a runaway producer can no longer exhaust memory.
2. **A full queue drops-and-reports, never blocks and never grows.** The channel uses
   `BoundedChannelFullMode.Wait`, and `Append` uses the non-blocking `TryWrite`: when the queue is full,
   `TryWrite` returns `false` (it does **not** block the producer), and `Append` fires the existing
   `DegradationOccurred` callback naming the dropped event and the cause ("queue is full … the durable writer
   is not keeping up"). The drop is observable, never silent. The never-throws, never-blocks `Append` contract
   from ADR-0002 §3 is preserved.
3. **The docs tell the truth: best-effort / capture-only, NOT lossless.** `IEventSink` and `ChannelEventSink`
   XML docs now state the two drop paths (full queue; drain-time writer failure) and direct anyone needing a
   guaranteed-durable write to the synchronous `IEventWriter`.
4. **Durability signal - deferred (DESIGN).** M-01 also suggested a `Task`/checkpoint durability signal so a
   caller can learn an event became durable. That changes the `void Append` contract / adds API surface and is
   a product decision; it is recorded as an AI-suggested enhancement, not implemented here.

## Honest scope
- This bounds memory and corrects the docs; it does **not** make the sink durable. By design the sink trades
  retention-under-overload for a producer that never blocks - appropriate for trace/telemetry capture, not for
  the system-of-record write (which is the synchronous `IEventWriter`).
- The default capacity (65,536) is a judgment call, not a measured optimum: large enough to ride out a typical
  fsync stall, small enough to bound memory. Consumers tune it via the constructor.

## Executable proof
`tests/Metatron.Tests/ChannelEventSinkTests.cs`:
- `A_full_bounded_queue_drops_and_reports_instead_of_blocking_or_growing_unbounded` - with a writer stalled on
  a gate (so the single drainer is blocked mid-write) and `capacity: 2`, flooding far past the bound: every
  `Append` returns without throwing or blocking, and the drop is surfaced through the `DegradationOccurred`
  callback ("queue is full"). The never-throws/never-blocks contract holds under a full queue.
- `Append_is_non_blocking_and_drains_in_order_when_under_capacity` - below the bound with a keeping-up writer,
  nothing drops and order is preserved.
- `Constructor_rejects_a_non_positive_capacity` - a zero/negative bound is refused.

## Consequences
- (+) The sink can no longer OOM the process under producer overload.
- (+) The honest contract (best-effort, drops reported) replaces a false "lossless" promise.
- (+) Additive, backward-compatible API: the `capacity` constructor parameter is optional and
  `DefaultCapacity` is new.
- (−) Under sustained overload the sink now drops (and reports) instead of buffering without bound - the
  intended, safer behavior, but consumers relying on the old unbounded buffering must size `capacity` or move
  to the synchronous writer.

**Versioning:** additive public API (a new `const` and an optional constructor parameter) - the `Metatron`
core public-API golden was deliberately re-baselined (two added lines: `DefaultCapacity` and the
`capacity = 65536` overload). Ships in the next release-hardening minor bump.
