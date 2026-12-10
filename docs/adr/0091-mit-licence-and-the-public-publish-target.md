# ADR-0091 - the licence is MIT, the publish target for a public release, and no commercial framing on a public surface

**Status:** Accepted
**Superseded in part by [ADR-0105](0105-the-export-redacts-internal-project-names.md) (2026-12-08):** the export no longer
carries replacement text for `CLAUDE.md`, because `CLAUDE.md` does not ship.
**Date:** 2026-09-27
**Supersedes (in part):** ADR-0021's *License* open-item ("`LICENSE.txt` still carries the original
proprietary/confidential text … a genuine open-source license must be chosen") and its *Publish target* bullet (the
private feed as the standing target). ADR-0021's rename decision itself stands in full. **Corrects, by dated pointer
rather than edit:** ADR-0002 ("paid product"), ADR-0003 (the private feed as *the* distribution), ADR-0005 ("publish
to the private feed"), ADR-0016 and ADR-0020 ("open-core"). **Decided by:** the repository owner delegated D1–D5 of
GitHub #64 in full, in writing, including the repository name.

## Context

`LICENSE.txt` has carried the **MIT licence** in full, copyright Jeff Weinstein, since 2026-06-14. ADR-0021 still
states that it carries proprietary/confidential text and that an open-source licence has yet to be chosen. Two
earlier adversarial reviews flagged that line as the single worst sentence in the repository for a public MIT launch,
and a June export "fixed" it by **editing the ADR in place** - which repaired the export and broke this repo's rule
that a decision is never rewritten.

Beyond the licence, a reader trying to answer *can I actually use this freely?* currently finds four different
answers: an MIT licence file, a README that says nothing about money, a roadmap saying revenue lives in products on
top, and two ADRs calling the project a paid product with an open-core strategy. The asymmetry is the cost, not any
one sentence.

## Decision

1. **The licence is MIT.** That is not a change; it is the removal of a claim that it is not. ADR-0021's licence
   open-item is closed here, and ADR-0021 receives a dated pointer to this ADR instead of an edit.
2. **A public release publishes to nuget.org.** The private GitHub Packages feed remains the target for the private
   line and the standing auto-publish flow; it is not the target of a public release, and no public surface documents
   it. The publish scripts stay in this repository and are **excluded from the public export**, which is what the
   committed export manifest already does - deleting them from the repository would fail four harness checks and
   remove the only proof that the pre-publish review gate is wired anywhere.
3. **No commercial framing ships on a public surface.** Remove, rather than disclose: there is no paid tier, so
   announcing an open-core strategy would publish an intention rather than a fact. The words *paid product*,
   *proprietary*, *commercial layer* and *open-core* come off the shipped documents and out of a test project's
   comment. The architectural stance they were tangled with - no server, no daemon, no hosting; embedded is the
   identity - stays, because that is a design decision and not a business model.
4. **`content-confidential` is never scrubbed.** It is a shipped capability with its own ADR, and it appears in a
   dozen correct places. A blanket search-and-remove of "confidential" would delete a true claim about encryption
   along with a false one about licensing.

## Consequences

- **The June export's in-place edit to ADR-0021 is to be reverted in the export**, so the public and private ADR text
  match and the immutability rule holds on both sides. Nothing in this repository needs reverting: the edit was made
  to the exported copy only.
- **Six ADRs gain a dated pointer.** None is edited. A reader of any of them is told, at the point of the stale
  sentence, where the current decision lives.
- **The export tooling carries the replacement text**, rather than a person remembering it. The June export's
  curation of `CLAUDE.md`'s auto-publish section existed only inside the export directory, so every rebuild lost it;
  the neutral versioning-and-packaging text now lives in the spec and is applied by the script.
- **THE PRIVATE LINE IS RENAMED, AND EVERY PRIVATE REMOTE REPOINTED, BEFORE THE PUBLIC REPOSITORY EXISTS.** This is
  an ordering constraint, not a preference. GitHub's documentation is explicit that renaming a repository leaves
  redirects from the old name and that **creating a new repository with the old name breaks them** - so if public
  `Architekt909/Metatron` were created first, every private clone still pointing at the old name would silently start
  resolving to the PUBLIC repository, and a push would land on the wrong side of the line. Rename to
  `Metatron-internal`, repoint the remotes, then create the public repository.
- **Creating the public repository and reserving the package identifiers stay out of scope here.** Both are outward
  and irreversible, and they happen after this lands and after the exported tree has been looked at. The four
  identifiers were recorded free on nuget.org in June - recalled, not current, and re-checked at that point.

## Alternatives considered

- **Disclose the open-core intent in the README** rather than removing it. Defensible, and rejected for now: it would
  document a business model that does not exist, and a reader who then found no paid tier would be right to wonder
  what else was aspirational.
- **Edit ADR-0021 in place**, as the June export did. Rejected: it is the one thing this repository's ADR rule
  forbids, and the reason the rule exists is that a rewritten decision leaves no trace of having been wrong.
- **Publish the packages from the export** by repointing the publish scripts at nuget.org. Rejected for this slice: a
  public script that pushes to a feed nobody outside can reach is worse than no script, and the release itself is an
  owner-gated, irreversible act.
