# ADR-0002 - Metatron: diagnostic trace, event serialization, and the replay oracle

**Status:** Accepted (workshop - refine by feel before it locks)
**Date:** 2026-06-01
**Builds on:** ADR-0001 (domain-agnostic foundation; opaque `kind`/`payload`; replay-to-sequence).

## Context
Solo dev, paid product, no QA. Bugs must be **traceable long after they happen**, and refactors must be
safe. Metatron is event-sourced and its **control/projection layer is deterministic** (LLM output is
opaque, non-authoritative content). That determinism is the prerequisite for both an analyzable trace
and a replay-based regression oracle.

> **Corrected 2026-09-27 - see ADR-0091.** "paid product" no longer describes this project: it is MIT-licensed
> (since 2026-06-14), there is no paid tier, and no commercial framing ships on a public surface. The reasoning above
> is untouched by that - a solo developer with no QA needs bugs to stay traceable whether or not anyone is paying.

> Adapted from a game's "flight recorder" ADR. **Does NOT transfer:** bit-for-bit replay of a simulation
> from a root seed - there is no seeded deterministic sim here, and LLM content is non-deterministic.
> **Transfers:** the trace format, the serialization pattern, the sink discipline, and a replay oracle
> scoped to the deterministic layer.

## Decision

### 1. Diagnostic trace projection (NDJSON)
Alongside the canonical **encrypted SQLite** log (ADR-0001), Metatron can emit a human-diagnostic
**NDJSON** trace: greppable, tail-able, diffable, append-only. For human bug-tracing, **not** the system
of record. It is written **post-redaction** and respects the encryption posture (encrypted/local-only if
it could hold anything sensitive). The canonical log stays the encrypted store.

### 2. Event serialization: stable `kind` + registry, not `[JsonDerivedType]`
Polymorphism by the stable `kind` string via a **registry + custom `System.Text.Json` converter** - NOT
`[JsonDerivedType]`, which would force Metatron to know every consumer's event subtypes (breaking
ADR-0001). An unknown `kind` reads back as **`RawUnknownEvent`** → forward-compatible: old traces stay
readable, new event kinds need **zero Metatron change**. Stable `kind` strings are a **compatibility
contract**.

### 3. Sink discipline: degrade, never crash
`IEventSink.Append` is **non-blocking and never throws** - a recorder/trace failure degrades, it does not
take down the daemon. A single **unbounded** channel drained by one background writer (lossless, ordered,
per-event flush). A two-channel variant (drop diagnostics under disk pressure, never drop
log-of-record events) is a documented future optimization.

> **Superseded in part by ADR-0041 (2026-06-17, M-01):** the channel is now **bounded** (an unbounded queue
> is an OOM footgun) and the sink is **best-effort, not lossless** - a full queue or a drain-time writer
> failure drops the event and reports it (never silent). The non-blocking / never-throws / degrade-not-crash
> contract above is unchanged.

### 4. Replay oracle - deterministic layer only
`record → replay → assert`: feed a captured event log into a fresh projection build and assert the
**projections are identical** (ADR-0001 replay / replay-to-sequence). The regression oracle for the
**deterministic control/projection layer**; **fuzzed over arbitrary event sequences with CsCheck** and
locked as a committed golden trace. **LLM output is captured but excluded from replay assertion** -
opaque, non-authoritative; wall-clock time is likewise diagnostic-only and excluded.

### 5. Degradation + validation are first-class recorded events
e.g. `DegradationOccurred`, `RedactionDegraded`, `ValidationRan`. Robustness becomes **observable and
testable**, never silent.

## Consequences
- (+) Every bug becomes an inspectable artifact - trace is analyzable (grep/diff), projections are replay-asserted.
- (+) Forward-compatible serialization; Metatron never learns a consumer's event types.
- (+) Consumers inherit tracing + the oracle for free.
- (−) Trace I/O + disk hygiene; stable `kind` strings are a compatibility contract to honor.
- (−) NDJSON is larger than binary (accepted; gzip available) and **must** respect the redaction/encryption
  posture so it never becomes a secret-leak path.
