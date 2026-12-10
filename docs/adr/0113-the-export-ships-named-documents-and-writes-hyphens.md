# ADR-0113: The public export ships named documents from two private folders and writes hyphens for em dashes

**Status:** Accepted. **Amended by [ADR-0115](0115-the-private-repository-is-named-and-the-export-writes-the-public-one.md)**
(decision 4: the release accepts the repository address the export rewrites in a readme).
**Date:** 2026-12-08
**Builds on:** [ADR-0105](0105-the-export-redacts-internal-project-names.md) (what the export redacts) and
[ADR-0106](0106-nuget-org-gets-the-private-feeds-own-packages.md) (what the release compares).

## Decision

1. From `docs/publication/` and `docs/release-hardening/` the public export ships only the files that
   `ExportPolicy.KeptFiles` names: essays the owner cleared, and the DEVLOG. Every other file in those folders stays out, a
   new one included. A commit that lacks a named file is refused before the destination is touched.
2. In every exported Markdown file, each em dash (U+2014) becomes a hyphen. Outside a code fence, one that opens a line's
   content is written `\-`, so that it stays text and does not become a list item or a heading underline. The export is
   refused while a Markdown file still holds an em dash.
3. The rule acts on the export's copy only. In this repository the documents keep their text, accepted ADRs included.

## Why

- The owner read these documents and wants them public: they show how the library was built and audited. The rest of both
  folders holds machine names, private paths and raw audit output.
- The folders stay excluded and the files are named one by one, so forgetting to update the list leaves a file out. The
  other way round, forgetting would publish it.
- The owner wants no em dash in his public text. Rewriting the accepted ADRs here would break the rule that an accepted
  ADR is not edited.
- A plain replacement changes how pages render: a line that opens with "- " is a bullet in Markdown.

## Consequences

- A package readme must hold no em dash in this repository. The nuget.org release compares each package built from the
  export with the private feed's package (ADR-0106) and refuses one whose readme the export rewrote.
- The rule reads lines, not a full Markdown tree, because the maintainer scripts take no package dependency. It knows code
  fences and no other block that spans lines, so a dash that opens a line inside another such block can render wrongly, for
  example with its backslash showing in an indented code block.

## What lost

- Shipping both folders and excluding the private files by name: it publishes any file nobody listed.
- A Markdown parser package: the scripts project ships and has no dependency, and a parser returns a tree, not the same
  text with one character changed.
