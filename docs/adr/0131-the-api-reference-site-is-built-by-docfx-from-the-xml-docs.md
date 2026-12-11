# ADR-0131: the API reference site is built by DocFX from the XML docs

**Status:** Accepted (decision 5 is **superseded in part by ADR-0132**: a docs-only change may refresh the site between releases)
**Date:** 2026-12-10

## Context

The four packages carry XML documentation on every public member. `GenerateDocumentationFile` writes it, and CS1591
fails the build when a public member has none (ADR-0087). A reader can see those docs only in an IDE, after adding a
package. There is no page that shows the whole public API before a reader adopts it.

## Decision

1. **DocFX builds the site.** `docfx` 2.82.0 is a local dotnet tool, pinned at that exact version in
   `.config/dotnet-tools.json` with `rollForward` false. It runs on .NET 10.
2. **The configuration is tracked.** `docs/api/docfx.json` takes the metadata of the four packable projects under
   `src/` (`Metatron`, `Metatron.Sqlite`, `Metatron.Testing`, `Metatron.Tool`) and builds them with the `default` and
   `modern` templates. `docs/api/index.md` is the landing page and `docs/api/toc.yml` the top menu. Git features are
   off in both stages, so no page links to a source file in any repository.
3. **The output is never committed.** DocFX writes the intermediate metadata (one `.yml` per type) to `docs/api/api/`
   and the site to `artifacts/api-docs/site/`. `.gitignore` ignores both.
4. **One maintainer script builds it.** `scripts/build-docs.cs`, run by `scripts/build-docs.sh` or
   `scripts/build-docs.ps1`, restores the pinned tool, deletes both output folders, and runs DocFX with
   `--warningsAsErrors`. Any DocFX warning or error fails the job with exit 1 and is repeated in its last lines. A
   broken cross-reference is such a warning: a `<see cref>` that resolves to nothing is `InvalidCref`, and an `<xref:>`
   in the landing page that resolves to nothing is `UidNotFound`. On success the job prints the site folder and its
   file count.
5. **Publishing is a manual release step.** At release time the maintainer runs the script in a clone of the public
   repository at the release tag, and pushes the contents of `artifacts/api-docs/site/` to that repository's
   `gh-pages` branch. GitHub Pages serves that branch. The script, the landing and `scripts/publish.*` publish nothing:
   the public repository has no CI, and the site is not part of a package.
6. **`Metatron.Tool` stays in the configuration.** It has no public types today, so it adds no page. Its public
   surface is the `metatron` command, which the README documents. A public type added to it later appears in the site
   with no change here.

## Why

- DocFX is the .NET Foundation's API documentation generator, under the MIT licence. It reads the projects and the
  XML docs the build already enforces, resolves every `cref` against the compiled code, and reports the ones it cannot
  resolve. A generator written here would have to do the same and would be worse at it.
- A local tool manifest pins the version per repository. A contributor needs only the .NET 10 SDK: `dotnet tool
  restore` fetches DocFX from nuget.org. Nothing is installed globally.
- Deleting the output first means a type removed from the source does not survive in the site from an earlier run.
- The site is built from the public repository, not this one, because the export redacts internal project names
  (ADR-0105). A site built here could show a name the export removed.

## Rejected

- **DefaultDocumentation or xmldocmd, writing Markdown.** Each renders the XML docs as Markdown files only. Navigation
  and search would need a second tool, a site generator, where DocFX is one tool.
- **A committed site.** The site is 437 generated files today. Committed, they would add to every release diff and
  drift from the source between releases.
- **Publishing from CI or from `scripts/publish.*`.** The public repository has no CI, and the landing publishes
  packages only. Tied to the landing, a failed Pages push would fail a landing.

## Consequences

- `dotnet tool restore` now also restores DocFX, so a restore needs nuget.org for one more package.
- A broken cross-reference fails `build-docs`, not `check`. The build already fails on a `cref` the compiler cannot
  resolve (CS1574), so `build-docs` adds the checks only DocFX makes, such as an `<xref:>` in the landing page.
- The site shows what the release tag holds. Between releases it can be older than `main`.
