# ADR-0019 - Metatron: the replay oracle as public Metatron.Testing API

**Status:** Accepted
**Date:** 2026-06-11
**Builds on:** ADR-0002 (the flight recorder / replay oracle - currently internal test
infrastructure), ADR-0001 (deterministic core via injected IClock/IIdGenerator). Roadmap Tier 3 #12.

## Context
Metatron's most novel asset is the golden replay oracle: record a session, commit the NDJSON
trace, and let the test suite fail if any future code change makes replay produce different state.
Today that harness lives in `tests/Metatron.Tests` (golden fixtures, comparison plumbing) and
guards *Metatron itself* - consumers can't use it to guard *their own* fold logic without
rebuilding the plumbing. No .NET event-sourcing library ships deterministic-replay regression
testing as a feature; for the open-source launch this is the capability most likely to make a
developer write a blog post. The survey found the demand forming independently: golden-master
testing is standard in ML, and agent-debugging practice is converging on record→replay.

## Decision
Productize the harness into public **`Metatron.Testing`** API (shape at spec time; capabilities
fixed now):
- **Record**: capture a session's events to a committed golden NDJSON trace (the ADR-0002 format,
  unchanged - it is already the diagnostic surface).
- **Replay + assert**: fold the golden trace through the consumer's projections with deterministic
  ports (`ManualClock`, `MonotonicIdGenerator`) and compare resulting state against a committed
  golden snapshot, with a first-divergence diff designed to be read by a human in CI output.
- **Volatility masking**: a declared mechanism for fields legitimately excluded from assertion
  (the ADR-0002 rule that nondeterministic content - e.g. LLM output payloads - is captured but
  not asserted), so consumers exclude deliberately instead of weakening assertions ad hoc.
- Metatron's own oracle tests are rewritten *on* the public API - we become the first consumer,
  which is the proof the API is usable.

**Versioning:** additive public API in `Metatron.Testing` → minor bump on landing.

## Consequences
- (+) Every consumer (ours and the public's) gets "commit a golden trace; CI fails if behavior
  drifts" for the cost of a fixture file - the strongest possible advertisement for the
  determinism discipline the whole kernel is built on.
- (+) Dogfooding forces the harness to be genuinely ergonomic before strangers see it.
- (−) Public API = compatibility surface: the golden trace format and comparison semantics become
  contracts; format evolution needs the same care as event kinds (versioned, never silently
  changed).
- (−) Clear docs must separate what the oracle asserts (deterministic fold state) from what it
  cannot (consumer I/O, LLM output) - overpromising "replay tests everything" would discredit the
  feature.
