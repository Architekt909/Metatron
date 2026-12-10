# ADR-0099 - The gate machinery is removed

**Status:** Accepted
**Date:** 2026-11-09
**Supersedes in part:** ADR-0094 (the launcher parity test and the `Launchers` class). The C# jobs and their two
launchers stay.

## Context

On 2026-10-30 the owner reset the machine-wide harness (`[internal project]\docs\RESET-PLAN.md`): sessions were policing
themselves instead of working, and the shared scripts this repo called were deleted from `~/.claude`. Section 9 of that
plan tells every repo to remove what it adopted. A guard left in place here now calls a script that no longer exists,
or refuses a publish for want of a verdict nobody can produce.

## Decision

1. **Hooks.** A clone's `core.hooksPath` points at `~/.claude/pipeline/hooks`: a secret scan on commit and a
   private-remote check on push. The maintainer's `.githooks/pre-push` is deleted. The public hook replaces it in
   `.githooks/`, so the export no longer swaps it in; contributors still enable `.githooks/` as `CONTRIBUTING.md` says.
2. **Publishing.** `scripts/publish.*` no longer run the pre-publish review, require a recorded verdict, or write a
   release anchor. `.release-anchors/` is deleted.
3. **The suite.** `test-full` runs the tests and returns their exit code. The false-green scan, the vacuity floor, the
   count-drop warning, the `[internal project] gate` wrap, the memory-pressure guard and `--local` are gone. `check` runs the same
   code. `scripts/test-windows.ps1` is deleted; `test-full --windows-only` remains.
4. **Tests of the gates.** The tests of the commit and push gates, the launcher parity tests and the tests of
   `prove-new-test` are deleted. The product tests are cut later, as their own step.
5. **`CLAUDE.md`** holds one line for testing, "Testing: follow `the maintainer's testing policy`", and no process mechanics.

## Consequences

- A green run now means what `dotnet test` says. A crashed test host that still exits 0 is no longer caught here; the
  owner accepted that trade in the reset.
- The public export still ships `check`, `pre-commit` and the two `.githooks/` hooks. They need only the .NET SDK.
- This ADR changes no package, so it ships in no version.
