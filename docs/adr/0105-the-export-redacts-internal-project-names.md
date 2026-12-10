# ADR-0105 - The public export ships no CLAUDE.md and redacts internal project names from one list

**Status:** Accepted
**Date:** 2026-12-08
**Supersedes in part:** ADR-0091 (its consequence "The export tooling carries the replacement text" for `CLAUDE.md`).

## Decision

1. The public export leaves out `CLAUDE.md`, `docs/ideas/` and ADR-0022. The table, the replacement texts and the code
   that edited `CLAUDE.md` for the export are deleted.
2. The export replaces each name on one list of the owner's internal projects with `[internal project]`, as a whole
   word, ignoring case. The export fails when a listed name is still in an exported file.
3. ADRs are redacted in the export only. In this repository they stay as accepted.

## Why

- `CLAUDE.md` instructs an agent working on the maintainer's own machines. It relies on his global instructions and his
  testing policy, which do not ship, and the contracts it names live in `/docs`. The owner ruled that it does not ship
  (the owner, 2026-12-08).
- The owner ruled that no internal project name ships, by one simple search-and-replace list, and that ADRs are
  redacted at least in the public copy (the owner, 2026-12-08).
- `[internal project]` uses square brackets because GitHub reads `<internal project>` as an HTML tag.
- ADR-0022 is the design of an internal project, so it is left out instead of redacted.

## What it replaces

- ADR-0091's consequence that the export tooling carries replacement text for `CLAUDE.md`.
- The per-project role phrases, their capitalisation rules and the list of files the name rules skipped.
