# ADR-0021 - Rename Chronicle → Metatron (open-source debut)

**Status:** Accepted
**Date:** 2026-06-12
**Supersedes:** ADR-0004 §1 ("keep the name"). ADR-0004's dependency-confusion **defense** (§2, exact-id
`packageSourceMapping`) is retained, now pinning `Metatron*`.

## Context
The project shipped as `Chronicle*` (four private NuGet packages). For the open-source release the name is
a liability:

- **MEASURED (nuget.org, 2026-06-12):** a search for `Chronicle` returns **74 packages**, including an
  **exact-ID match** (`Chronicle`, a logging adaptor) we can never own, plus a **direct event-sourcing
  collision** `Cratis.Chronicle` (~121k downloads), `Chronicle_` (a saga library, ~282k), and
  `SprayChronicle`. The name is both taken and crowded in our own domain.
- **MEASURED:** a search for `Metatron` returns **0 packages** - `Metatron`, `Metatron.Sqlite`,
  `Metatron.Testing`, `Metatron.Tool` are all free and the exact match is available.

ADR-0004 chose to **keep** the Chronicle name and defend private consumption with package source mapping.
That holds for a private feed, but it does not give us a discoverable, ownable identity on the public
registry - which an open-source debut requires. So we reverse the *keep-the-name* half of ADR-0004.

## Decision
Rename the project - directories, solution, namespaces, assemblies, the four package IDs, the CLI command,
and the `*_NUGET_PAT`/test/measurement env vars - from `Chronicle*` to `Metatron*`. No org/company prefix
(ADR-0001's company-agnostic stance stands: `Metatron`, not `Company.Metatron`). Continue versioning at
**0.19.0** (the `0.x` line carries no stability promise, so a breaking rename is acceptable).

**Rename is persistence-safe** except for key material. Event `kind` strings are consumer-owned (the
foundation defines none), the SQLite schema and the NDJSON trace use generic field names, and
deserialization is keyed by the stable `kind` string - **not** by CLR/assembly-qualified type names - so
renaming namespaces/assemblies does not break reading existing logs.

**Key-scope strings are renamed too** (deliberate - for a clean keystore identity on the public debut):
`chronicle-chain` → `metatron-chain`, `chronicle-payload-master` → `metatron-payload-master`, the macOS
Keychain default service `Chronicle` → `Metatron`, and the libsecret default schema `org.chronicle.keys` →
`org.metatron.keys`. **Consequence:** an existing encrypted database can no longer locate its keys in the OS
keystore and must be **rebuilt/rekeyed**. Accepted because the only existing databases are the owner's own
dev consumers; production data is not at stake.

## Consequences
- (+) Uncontested, exact-match-available package identity for the open-source release; no domain collision.
- (+) ADR-0001's company-agnostic naming is preserved.
- (+) ADR-0004's supply-chain hardening is kept - exact-id source mapping now defends the currently
  *unclaimed* public `Metatron*` IDs against a future accidental clash or deliberate squat.
- (−) **Breaking for every consumer**: bump `PackageReference`
  `Chronicle*` → `Metatron*` (≥ 0.19.0), update `using` directives, `nuget.config` patterns, and any
  `chronicle` CLI calls. The repo-agnostic migration guide is `docs/metatron-rename-prompt.md`.
- (−) **Existing encrypted databases must be rebuilt** (the key-scope strings moved).
- (−) Versions `0.1.0`–`0.18.0` remain published as `Chronicle*` on the private feed (immutable history).

## Open items (owner decisions, not blocked by this ADR)
- **License:** `LICENSE.txt` still carries the original *proprietary/confidential* text (copyright holder
  updated to Jeff Weinstein). A genuine open-source license must be chosen before the public release - a
  rename does not relicense.

> **Corrected 2026-09-27 - see ADR-0091.** The bullet above has not been true since 2026-06-14: `LICENSE.txt`
> carries the **MIT licence** in full, copyright Jeff Weinstein, and this open item is closed. Left standing rather
> than rewritten, because a decision is never edited here - and because an ADR that was wrong about its own licence
> is worth being able to find.
- **Publish target:** the standing auto-publish flow targets the **private GitHub Packages feed**. A public
  **nuget.org** debut under the new IDs is a separate feed + API key + a first externally-visible publish -
  an explicit owner decision, out of scope here.

> **Corrected 2026-09-27 - see ADR-0091.** That owner decision has been taken: a public release publishes to
> **nuget.org**. The private feed remains the target of the private line and of the standing auto-publish flow, and no
> public surface documents it.
