# ADR-0084 - Metatron: expose the library version at runtime (`MetatronVersion.Current`)

**Status:** Accepted
**Date:** 2026-07-17
**Builds on:** ADR-0001 (opaque envelope; the wire format is forever), ADR-0017/0032 (the tamper-evident,
fork-free chain a consumer diagnoses across versions), ADR-0027 (trim/AOT-safety), ADR-0003 (public-API approval).

## Context
A consumer ([internal project], the agent flight recorder, whose Book is a Metatron store) needs durable **version
provenance**: given a recorded event, *which Metatron kernel version wrote it?* Several sibling consumers hit
historical chain forks and could not distinguish a PRE-fix straggler from a POST-fix residual gap, because the
writing Metatron version lived only in an ephemeral, out-of-band trace - never durably. Yet Metatron records its
own version **nowhere** (the `events` table, `chain_head`, and `stream_keys` carry none; `schema_version` is the
CONSUMER's payload-schema version; `PRAGMA user_version` is the migration counter) and exposes **no** public API
for it.

Two ways to close the gap were weighed:
- **Per-event stamp in `EventEnvelope`** - rejected. A published envelope field is permanent (ADR-0001: the wire
  format is forever), it is per-event bloat, and it is redundant - the writer version rarely changes within a run.
  It would also grow the tamper-evident frame for little forensic gain.
- **Expose the version; let the consumer stamp it** - chosen. Metatron surfaces its own version; the consumer
  records it where and at whatever granularity it needs (e.g. a `run.started` provenance event in its own stream).
  Zero format change, zero new permanent obligation on the log.

## Decision
Add a public `Metatron.MetatronVersion.Current` (a `string`) in the core `Metatron` assembly, returning the
library's clean semantic version (e.g. `"0.42.0"`) - identical to the published NuGet package version, with any
deterministic/SourceLink `+<git-sha>` build-metadata suffix trimmed so the value is stable across rebuilds of one
release. It is resolved once from the assembly's `AssemblyInformationalVersionAttribute` (falling back to the
numeric assembly version) and cached. The read is reflection over **assembly-level metadata only**, so it stays
trim- and AOT-clean under the strict analyzers (ADR-0027). Metatron does **not** write the value into the log or
the chain - that is the consumer's call.

## Consequences
- (+) A consumer can make version provenance durable in its OWN stream, so cross-version chain-integrity
  forensics no longer depends on out-of-band build metadata.
- (+) No envelope/format change: the opaque-envelope and forever-wire-format rules (ADR-0001) are untouched, and
  the tamper-evident frame does not grow.
- (+) Single-sourced to each release's `<Version>`; the value tracks AUTO-PUBLISH bumps automatically, and a
  shape-based test guards it without pinning a release number.
- (−) Provenance is opt-in: a consumer that never stamps the value gets no durable record. That is the correct
  layering - Metatron owns the value, the consumer owns where it lands.
- Scope: this is the ONLY runtime self-version report; it is not a build-info dump and adds no reflection over
  open/consumer types.
