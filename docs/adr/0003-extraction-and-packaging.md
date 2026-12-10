# ADR-0003 - Metatron: extract to its own repo + private NuGet feed (now, not later)

**Status:** Accepted
**Date:** 2026-06-02
**Supersedes:** the **Build & extraction** decision in `docs/adr/0001` ("extraction is deferred
and optional… not now"). The rest of 0001 (scope, governance, IN/OUT, opaque payloads) stands unchanged.

## Context
0001 bet that **only one consumer needed Metatron for now**, so it lived as foundation projects inside its
original host solution and extraction was deferred as premature. That premise is now dead. Metatron has
**several real or imminent consumers** - some current and far along, others planned - each of which rides
Metatron's log + replay (and, for some, the full flight-recorder/traceability), tracked in
INTEGRATION-FOLLOWUPS.

0001's own promise was "extraction is cheap **because the boundary is clean**." That cheapness has a shelf
life: every consumer that couples to Metatron-while-it's-fused-inside-its-host makes the extraction more
expensive, not less. With ≥2 consumers ready now, the cheap moment is **now**.

## Decision
Extract Metatron into its **own git repository** and distribute it as **versioned NuGet packages on a
private feed**. No monorepo, no git submodules.

> **Corrected 2026-09-27 - see ADR-0091.** The private feed is still where the private line publishes, and it is
> NOT where a public release publishes: that goes to **nuget.org**, and the publish scripts are excluded from the
> public export. The extraction decision itself - own repository, versioned packages, no submodules - stands.

- **Repo:** `Architekt909/Metatron` (private). Houses `Metatron`, `Metatron.Sqlite`,
  `Metatron.Testing`, their tests + the committed replay-oracle golden, and the house build infra
  (strict `Directory.Build.props`, `.editorconfig`, `.gitattributes`, `BannedSymbols.txt`, gate scripts,
  githooks, a `Metatron.slnx`).
- **Three packages** (so a consumer takes only what it needs): `Metatron` (pure ports/serialization/
  projections), `Metatron.Sqlite` (encrypted WAL adapter + key provider + migrations), `Metatron.Testing`
  (in-memory doubles). Inter-package deps flow `Sqlite → Metatron`, `Testing → Metatron`.
- **Feed:** **GitHub Packages**, private. Source `https://nuget.pkg.github.com/Architekt909/index.json`.
  Auth via a GitHub PAT (classic) with `write:packages` + `read:packages` (+ `repo` for private). **The
  token lives only in user-level NuGet config or an env var - never in any committed file.** Repo-level
  `nuget.config` declares the *source URL only*, no credentials.
- **Versioning:** semver, consumers pin. **Start at `0.1.0`** - the `0.x` line gives freedom to adjust the
  public-port surface as more consumers become real and shake it out. Graduate to `1.0.0`
  once ≥2 consumers are stably on it.
- **Release ergonomics:** a `publish.ps1` / `publish.sh` in the Metatron repo does
  bump-aware `dotnet pack -c Release` + push of all three packages in one command (PAT from env). The
  dev loop is: change → bump → `./publish` → bump the version pin in the consumer → restore.
- **Extraction style:** clean copy of the projects into the new repo (origin history remains in the host
  solution's log as `KER-0..KER-5`). History-preserving subtree split is available but not worth the risk/effort.

## Consequences
- (+) The clean-boundary promise of 0001 is **cashed in while it's still cheap** (one consumer fused, not several).
- (+) Downstream consumers consume a pinned package - no drift, no copy-paste, no coupling to
  the host solution's repo. Each upgrades Metatron deliberately, on its own schedule.
- (+) Metatron gets its own CI/tests; platform drift caught in its own matrix.
- (−) GitHub Packages won't let you **overwrite** a published version - every change ships a new version
  number (bump, don't replace). Mildly annoying during tight co-dev; a local folder feed is an optional
  fast inner-loop escape hatch if it bites.
- (−) One-time PAT auth per machine (the only manual step; tokens kept out of git).
- (−) A consumer currently on a bespoke event-sourcing impl must rip it out to adopt the package - real
  work, tracked in INTEGRATION-FOLLOWUPS, done on that consumer's schedule.

## Migration (two slices, review gate between)
1. **Carve out + publish `0.1.0`** - stand up the Metatron repo, move projects + tests + build infra,
   green standalone (46 tests), pack + push the three packages to the private feed.
2. **Convert the host solution to consume the package** - drop the in-solution Metatron projects, swap
   project references for `PackageReference`s at `0.1.0`, restore, the host's tests green against the
   package. (Other consumers' adoption is separate, later, per INTEGRATION-FOLLOWUPS.)
