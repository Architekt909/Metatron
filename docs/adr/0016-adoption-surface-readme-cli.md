# ADR-0016 - Metatron: adoption surface - public README, quickstart, and a CLI inspector

**Status:** Accepted
**Date:** 2026-06-11
**Builds on:** ADR-0002 (NDJSON trace - the format the CLI exports), ADR-0003 (packaging).
Roadmap Tier 2 #9. Partially gated on the open-sourcing name decision (roadmap gate #1).

## Context
Metatron's docs are excellent for *us* (ADRs, specs, this contract) and nonexistent for a
stranger. Open-source adoption is decided in the first five minutes: a developer needs to see what
it is, run something, and look inside the artifact it produces. Today there is no public-facing
README, no quickstart, and - because the log lives in an *encrypted* SQLite file - no way for a
curious developer to even look at an event log without writing code. First impressions are the
difference between a star and a closed tab; this is as load-bearing for the open-core strategy as
any code feature.

> **Corrected 2026-09-27 - see ADR-0091.** There is no open-core strategy for it to be load-bearing for: no paid
> tier exists, so the framing came OFF the shipped documents rather than being disclosed. The adoption argument is
> unchanged and matters more under MIT, not less - read "the open-core strategy" as "adoption".

## Decision
Three deliverables, kernel-scoped (none change runtime behavior):
1. **Public README**: the positioning sentence, a 20-line quickstart (append → replay →
   time-travel via ADR-0009), the three-package map, and links into docs/. Written for the
   outside reader; internal docs stay the source of truth (link, don't copy).
2. **Quickstart sample**: one small runnable project exercising append, projection, replay-to-
   sequence, snapshot, and the golden-trace test pattern - doubling as living documentation that
   compiles on every build.
3. **`metatron` dotnet CLI tool** - RECOMMENDATION: a fourth package (`Metatron.Tool`), a
   `dotnet tool` wrapping existing kernel APIs: `inspect` (list events/streams), `stats`
   (`GetStorageStats`/`GetStreamSizes`), `export` (NDJSON trace out), `verify` (integrity check;
   gains teeth when ADR-0017's hash chain lands). Key material supplied per existing
   `IKeyProvider` mechanisms - the tool never weakens the key-handling rules and never writes to
   the log. Read-only by design.

**Versioning:** README/sample are docs-adjacent; the CLI is a new package starting at the current
line's version. No core API change.

## Consequences
- (+) A stranger can evaluate Metatron in minutes, including looking inside an encrypted log they
  just created - the "front door" the open-core model needs.
- (+) The CLI gives *us* a diagnostic tool for consumer databases today, before any public release.
- (−) A fourth package to version and publish (publish scripts updated accordingly).
- (−) The CLI is technically an executable in a "headless library" repo; scope stays
  inspection-only - the moment it grows write/admin features it has left the kernel (NOTs apply).
- (−) Public README naming/branding is blocked on the name decision; structure and sample are not.
