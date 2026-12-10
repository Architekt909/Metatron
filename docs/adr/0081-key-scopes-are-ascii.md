# ADR-0081 - Metatron: project-isolation key scopes are ASCII-only

**Status:** Accepted
**Date:** 2026-07-13
**Supersedes:** ADR-0076 §"scope is NFC-normalized" - the scope is no longer Unicode-normalized; it must be
ASCII, and a non-ASCII scope is rejected. Everything else in ADR-0076 (the frozen `mtks1-` mapping, length-framed
collision resistance, the byte-exact NAME, the golden discipline) stands unchanged.
**Relates to:** ADR-0027 (trim / Native-AOT safety), ADR-0014 (cross-platform key providers).

## Context
ADR-0076 froze the `(scope, name) → key name` mapping and, to keep a scope stable across platforms, ran the scope
through Unicode NFC normalization before framing: the same logical scope can arrive decomposed (NFD, common from
macOS filesystem APIs) or composed (NFC, common on Windows/Linux), and normalizing collapses the two so one
project lands on one key namespace everywhere.

Round 4's cross-model audit (F19) found that this normalization is not actually portable. `string.Normalize`
depends on **ICU** (International Components for Unicode), and the canonical trimmed / Native-AOT publish profiles
set `InvariantGlobalization=true`, which drops ICU. In that mode `string.Normalize` **silently no-ops** - VERIFIED
at runtime: a scope given as NFD and the same scope given as NFC resolve to two *different* `mtks1-` names on an
invariant-mode build, while resolving to one name on a full-ICU build. A consumer who mints a scoped store on one
build and reopens it on the other would find the keys unreachable - silent data lockout. The failure is invisible
(no exception; a plausible-looking but wrong key name).

Making the normalization itself portable was considered and rejected: there is no BCL normalization API that does
not use ICU, and hand-rolling Unicode NFC needs the full composition tables - a large dependency for a rare need.
The far simpler, universally-safe property is already in hand: **an ASCII scope needs no normalization at all**
(NFC is the identity on ASCII), so it is byte-stable on every OS, architecture, and build, ICU present or not.

## Decision
A project-isolation **scope must be ASCII**. `KeyNameScope.Resolve` rejects a non-ASCII scope with a clear
`ArgumentException` ("a Metatron key scope must be ASCII … encode a non-ASCII identity to ASCII yourself before
scoping") rather than normalizing it. Rationale:

- **Correctness on every build.** An ASCII scope resolves to the same key on a full-ICU build and a trimmed /
  Native-AOT build alike; the whole class of "silent divergence when ICU is absent" is removed, not merely
  detected.
- **The frozen mapping is unchanged.** Normalizing an ASCII scope was always a no-op, so the `mtks1-` output for
  every ASCII scope is byte-identical to the pre-0081 encoding - the ADR-0076 known-answer golden is untouched. No
  existing ASCII-scoped store is affected (real scopes are ASCII project identifiers). `v1` and the domain tag are
  unchanged; only non-ASCII scopes, which could never have opened reliably across builds anyway, now fail loudly.
- **Fail loud, never silent.** A rejected scope is an actionable error at the call site, not a store that opens on
  one machine and not another.
- **The NAME is untouched.** Only the scope is constrained. The logical key name stays byte-exact (never
  normalized, never ASCII-restricted): it carries no cross-encoding hazard the caller does not control, and
  Metatron's own names are ASCII regardless.

This is safe to adopt now precisely because Metatron is pre-public: there are no external consumers pinned to
non-ASCII-scope behavior, and internal consumers use ASCII scopes.

## Consequences
- (+) Scoped stores open identically on every OS and publish profile, including trimmed / Native-AOT builds that
  ship without ICU - no ICU dependency for the frozen key-name contract at all.
- (+) A misuse (a non-ASCII scope) is caught loudly at `Resolve`, never silently mis-keyed.
- (+) Simpler mechanism: no normalization, no runtime ICU-availability probe.
- (−) A consumer that genuinely wants a non-ASCII project identity must encode it to ASCII themselves (punycode,
  hex, base32url, …) before scoping. This is a deliberate, documented boundary, and the exception message says so.
- **Verification:** the ASCII-scope golden known-answers are unchanged (proving the encoding did not drift); new
  tests pin that a non-ASCII scope throws `ArgumentException` with an actionable message, that ASCII scopes are
  byte-stable, and that the NAME stays byte-exact (a composed vs decomposed name spelling remain distinct).
