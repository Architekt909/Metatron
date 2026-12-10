# ADR-0001 - Metatron: the internal event-sourcing foundation

**Status:** Accepted (workshop - refine by feel before it locks)
**Date:** 2026-06-01
**Scope note:** Lives **inside the first consumer's repo/solution** as foundation projects (`Metatron`,
`Metatron.Sqlite`). **Not a separate program.** Domain-agnostic so it can be lifted into its own
package later if another consumer reuses it.

> Namespace root is **`Metatron`** - deliberately **not** under a company-name prefix (e.g.
> `Company.Metatron`), so it survives a company rename and an eventual extraction.

## Context
The first consumer needs an append-only event log, fold/replay, encrypted SQLite at rest, a key provider,
and common ports. **Another consumer** (a separate, future project) will want the same plumbing. Rather
than tangle that plumbing into the first consumer's domain logic - or write it twice across two products -
it is isolated as a **domain-agnostic foundation layer inside the first consumer's solution.** One engine,
used by the first consumer now and liftable for another consumer later. No second repo, no "build one
program then another": Metatron is just the first projects in that solution, with a clean boundary.

## Decision
`Metatron` is a **framework for event-sourced apps, not a shared schema.** It knows nothing about any
consumer's domain types.

**IN scope:**
- **Event envelope:** `id`, `sequence`, `occurred_at`, `stream_id`, `kind` (opaque string), `payload`
  (opaque JSON), `schema_version`. `kind`/`payload` are **opaque to Metatron** (serialization: ADR-0002).
- **`IEventLog` / `IEventSink`** ports + a **WAL SQLite** adapter. Append-only, monotonic `sequence`.
- **Fold/replay** + an **`IProjection`** seam, including **replay-to-sequence** (reconstruct any
  projection's state at an arbitrary past point - consumers' versioning + drift ride this).
- **Encrypted-at-rest SQLite substrate:** keyed connection (`Password` + `SQLitePCLRaw.bundle_e_sqlite3mc`),
  WAL, migrations, and an **extension-load hook** so a consumer can load its own extension. The extension
  itself is not in Metatron.
- **Key handling:** `IKeyProvider` (OS keychain / DPAPI / libsecret) + HMAC helper. Key never enters the log.
- **Common ports:** `IClock`, `IIdGenerator`, `ILogSink`, `IConfigStore`.
- **Diagnostic trace + replay oracle:** ADR-0002.

**OUT of scope (each consumer owns its own domain):** anything that needs to know what a consumer's
domain objects are - domain-specific projections, retrieval/query semantics, policy, versioning rules,
transport/server surfaces, and the like all live in the consumer, never in Metatron.

## Governance (load-bearing - this is what keeps it extractable)
- No domain types ever enter Metatron; payloads stay opaque.
- **Architecture tests** assert the consumer projects depend only on Metatron's **public ports**, and that
  no consumer type leaks into Metatron.
- If/when extracted to its own package: semver, and consumers pin a version.

## Build & extraction
- Built **first**, within the solution - Phase 1 of `docs/ExecPlan-v1.md` (slices `KER-*`).
- **Cross-machine sync is deferred** (neither use needs it yet).
- **Extraction is deferred and optional:** when another consumer wants Metatron, lift `Metatron` +
  `Metatron.Sqlite` into their own package - cheap, because the boundary is already clean. Not now
  (premature for a solo dev pre-code). See `docs/INTEGRATION-FOLLOWUPS.md`.

## Consequences
- (+) The hard infra is written **once** and the consumer stays lean; reuse is structural, not bolted on.
- (+) **Replay-to-sequence gives versioning + drift for free.**
- (+) One repo, one solution - nothing to juggle now; extraction stays available with zero rework later.
- (−) Boundary discipline (domains out of Metatron) must hold, or extraction stops being cheap.
