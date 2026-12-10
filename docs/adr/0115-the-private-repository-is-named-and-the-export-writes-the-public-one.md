# ADR-0115: This repository's files name the private repository, and the public export writes the public one

**Status:** Accepted
**Date:** 2026-12-09
**Builds on:** [ADR-0091](0091-mit-licence-and-the-public-publish-target.md) (rename the private repository to
`Metatron-internal` before the public one exists) and [ADR-0114](0114-nuget-org-gets-a-fresh-pack-of-the-export.md)
(what nuget.org receives).

## Decision

1. **The tracked files name the private repository.** The publish scripts' release target, the four packages'
   `RepositoryUrl` and `PackageProjectUrl`, and the four package readmes name the repository by its private name.
2. **The export writes the public name.** The public export rewrites the private repository's full name, in any letter
   case, to `Architekt909/Metatron` where it stands alone: no GitHub name character before it, and none after it but a
   `.git` suffix or a period that ends a sentence. It refuses an export where the private full name survives in any
   file's path or bytes, so a longer name that holds it stops the export for a person to look at. The bare word
   `Metatron-internal`, as ADR-0091 uses it, is history and ships unchanged.
3. **The CHANGELOG's old link block goes.** Its eight lines linked versions 0.28.0 to 0.35.2 to the repository root,
   not to a release of each version.
4. **ADR-0113's readme consequence narrows.** The export rewrites the repository address in each package readme, and
   the release accepts that one rewrite (ADR-0114). A readme with any other rewrite, an em dash included, is still
   refused.

## Why

- The owner ruled the names this way (the owner, 2026-12-09): the private repository is the real one, and the public repository
  receives exported releases from it.
- GitHub Packages connects a pushed NuGet package to the repository its `RepositoryUrl` names (GitHub Docs, "Working
  with the NuGet registry"). A private package that names the public repository therefore connects to it.
- A landing publishes a GitHub release on the repository the publish scripts name, so they name the private one.
- The owner dropped the old link block (the owner, 2026-12-09).

## Consequences

- The private feed's packages from 0.63.2 on link to the private repository; nuget.org's copies link to the public one
  (ADR-0114).
- A new file that names the private repository is rewritten in the export, and an export that misses one refuses.
- A landing's release needs a repository of the private name: the publish scripts name no other.
