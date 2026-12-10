# Spec - Metatron replay oracle (the public `Metatron.Testing` API)

> The *why* lives in [ADR-0019](../adr/0019-public-replay-oracle-api.md); this is the *what* and *how*. The trace
> format is ADR-0002's; the determinism it relies on is ADR-0001's.

## The consumer workflow: commit a golden trace, and the build fails if behavior drifts

```csharp
// 1. Pin the trace: under METATRON_REBASELINE=1 this writes it; otherwise it verifies it.
var events = ReplayOracle.VerifyTrace("my-session.ndjson", recordedEvents);
// 2. Fold it through your projection, with deterministic ports.
var view = ReplayOracle.Fold(events, () => new MyProjection());
// 3. Pin the resulting state, serialized by you into any stable string.
GoldenFile.VerifyText("my-session.state.txt", view.SerializeForGolden());
```

`MyProjection` and `SerializeForGolden` are the consumer's own.

## Surface (package `Metatron.Testing`)

| Member | Contract |
| --- | --- |
| `ReplayOracle.ToTrace` / `FromTrace` | Convert between NDJSON trace text and envelopes: one per line, in the ADR-0002 format. |
| `ReplayOracle.VerifyTrace(name, events, mask?)` | The golden-trace workflow. Under `METATRON_REBASELINE=1` it rewrites the golden. Otherwise it asserts that the events equal the golden (after the mask) **and** that each line is byte-stable: parsing a line and writing it again reproduces it exactly. It returns the golden's events, ready to fold. A hidden `[CallerFilePath]` parameter locates the golden. |
| `ReplayOracle.AssertEquivalent(expected, actual, mask?)` | The comparison at the core. On a mismatch it throws a **readable diff of the first difference**: the event index, then each differing field with both values, meant to be read straight from the test output. A difference in length names the index of the first extra or missing event. |
| `ReplayOracle.Fold(events, factory)` | Resets a fresh projection from `factory`, folds the events into it and returns it. Replay always starts from empty (ADR-0001). |
| `TraceMask` | Declares which fields are volatile (the ADR-0002 rule, in code): `MaskIds`, `MaskOccurredAt`, and `MaskedPayloadKinds` (for example, LLM output: recorded, but not asserted). Masking is per field and explicit, so nobody weakens a whole assertion to get past one volatile value; everything not masked is still asserted in full. |
| `GoldenFile` | The committed-fixture mechanics, public: `ShouldRebaseline` (true under `METATRON_REBASELINE=1`, the **only** supported way to rewrite a golden), `Read` and `Write`, and `VerifyText` for state snapshots (with a diff at the first differing character). Fixtures live in `Golden/_Fixtures/` beside the calling test file. |

## Contracts this API freezes

- **How the trace format may evolve.** The format is now a public compatibility surface. Envelope fields are only
  ever **added**, always **optional**, and **omitted when null**; an absent field reads as null. So a committed
  golden stays byte-valid forever. The ADR-0011 fields were added under exactly this rule, and the per-line
  byte-stability check in `VerifyTrace` enforces it on every run.
- **How events are compared.** Every envelope field must be equal, except the fields a `TraceMask` explicitly
  declares volatile.

## What the oracle asserts, and what it does not

It asserts **deterministic fold state**: events in, projection state out, under injected ports (`ManualClock`,
`MonotonicIdGenerator`). It cannot assert a consumer's I/O, side effects, or the *content* of payloads that are
legitimately non-deterministic (LLM output); those are declared with `TraceMask` and recorded without being asserted.
Claiming that "replay tests everything" would discredit the feature, so this section states the limit.

## Metatron uses it on itself

Metatron's own oracle tests use this public API: `ReplayOracleTests`, `SnapshotOracleTests` and
`EnvelopeMetadataOracleTests` pin their committed goldens through `ReplayOracle.VerifyTrace`. `scripts/replay-baseline.*`
re-records those goldens under `METATRON_REBASELINE=1`.

## Consumer prerequisite

A golden is located through `[CallerFilePath]`, so a consumer's **test** project must set
`DeterministicSourcePaths=false`. A CI build with `ContinuousIntegrationBuild=true` remaps source paths, which would
make the goldens look missing in CI only. `GoldenFile`'s documentation says so too.
