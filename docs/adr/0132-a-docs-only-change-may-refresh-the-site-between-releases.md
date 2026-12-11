# ADR-0132: a docs-only change may refresh the docs site between releases

**Status:** Accepted
**Date:** 2026-12-11
**Supersedes in part:** ADR-0131, decision 5 (the site is built only at the release tag)

## Context

ADR-0131 builds the docs site in a clone of the public repository at the release tag, so the site shows the API of
the version a reader can install. The site also holds the guides. A fix to a guide's words therefore waited for the
next version, even when nothing else changed. On 2026-12-11 two guide fixes landed one day after 0.63.3, and the
tag `v0.63.3` did not hold them.

## Decision

1. **At a release, nothing changes.** The site is built at the release tag, as ADR-0131 says.
2. **Between releases, a docs-only change may refresh the site.** The maintainer may build the site from the public
   repository's `main` when `main` differs from the latest release tag only in Markdown files and in the docs build
   (`scripts/build-docs.*`, `docs/api/`). `git diff --name-only <tag> main` shows it: no file under `src/`, `samples/`
   or `tests/` and no project file may appear. The API pages then come out the same as at the tag.
3. **Anything else waits.** If `main` holds a change to code, samples or a project file, the site waits for the next
   release, because a sample snippet or an API page could then describe what no package holds yet.

## Why

A guide is prose about the released version. Fixing its words does not change what it describes, so holding the fix
back only leaves readers with the wrong words longer. The check in decision 2 keeps what ADR-0131 protects: the API
pages and the sample snippets match the released packages.

## Consequences

- The site's guides can be newer than the release tag; its API pages and snippets cannot.
- The refresh is the same manual step as at a release: build, then push `artifacts/api-docs/site/` to `gh-pages`.
