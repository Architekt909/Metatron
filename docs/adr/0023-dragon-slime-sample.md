# ADR-0023 - dragon-slime: a game-developer sample + replay-parity self-verification

**Status:** Accepted; its critical-strike rule is superseded by [ADR-0107](0107-slime-crit-grows-with-level.md), its causation rule (:36) by [ADR-0109](0109-slime-turn-is-one-batch.md), and its kill-score formula (:47-48) and spawn kind `slime.spawned` (:37) by [ADR-0111](0111-slime-matches-the-hero-draws-a-difficulty-and-has-a-face.md)
**Date:** 2026-06-14
**Scope note:** Lives in `samples/` (working title `samples/DragonSlime`), `IsPackable=false`,
`MetatronStrict=true`, listed in `Metatron.slnx`. Not shipped as a NuGet package. It is **adoption
surface** - it extends ADR-0016's quickstart - and it uses **only Metatron's public ports**. No
trademarked name ships (folder/product name is `dragon-slime` / "Slime & Sequence", never "Dragon
Warrior"/"Dragon Quest").

## Context

ADR-0016 gave the public front door a correct but dry quickstart. Game developers are a
high-leverage adoption audience, and a turn-based game is the cleanest possible illustration of
event sourcing: **current state is a fold over events**, the **log is the save file**, and
**deterministic replay is a debugger**. A fun sample that demonstrates all three - and that
*proves itself correct* deterministically - is worth more than a paragraph of README claims.

Two things must be true at once: it has to be *fun* (so devs actually run it and share it), and it
has to *exercise the determinism guarantee* (so it doubles as a dogfood proof, not marketing).

## Decision 1 - the sample (`dragon-slime`)

An endless ASCII/TUI (text user interface) battler: the player fights an unending series of slimes
that ramp from storybook-easy to mathematically unwinnable. Two run modes in **one** project:

- **`play`** - interactive battle loop. Every turn appends events to a real **encrypted
  `SqliteEventStore`**. The whole game state is an `IProjection` folded over the session's stream.
  Quit mid-battle and relaunch → the log folds back to the exact prior state (the save-system demo).
- **`replay <session.db>`** - opens a saved session **read-only**, walks its events in order, and
  re-runs the *same* turn-render fed from the **logged actions and logged outcomes**. Keyboard input
  is refused. Deterministic playback; a movie of the session. Same render path as `play` - only the
  input source differs (keyboard → event log).

**Event model** (one stream per session, following the [internal project] envelope conventions): `streamId =
sessionId`, `correlationId = sessionId`, `causationId =` the prior event's id, `schemaVersion = 1`.
Kinds: `game.started` (carries the RNG seed), `slime.spawned`, `hero.acted`, `slime.acted`,
`hero.leveled`, `score.changed`, `hero.died`. Payloads carry **semantic state and resolved
outcomes only** (the granularity law) - never UI text.

**Game math** (named, public curves; constants are starting points to tune): leveling is the
Pokémon medium-fast group, **total XP to reach level L = L³**. Hero `maxHp(L) = 100 + (L−1)·15`;
`attack(L) = 8 + L·4` × a 0.85–1.00 roll; critical strike is a 35% gamble at ×2.0, else ×0.5;
dodge has a small capped base plus an exponentially-decaying level-up surge (hard-capped at 0.75 so
the game stays winnable-then-not). Slime HP is superlinear; slime **damage is tuned to the player's
*expected* HP at the monster's level, not actual HP**, with a damage fraction that ramps until the
intended player can no longer out-DPS it → unwinnable on a smooth curve. Score `+= round(10 ·
monsterLevel²)`.

**Flavor text** is **cosmetic-only**: chosen at render time from a fixed pool keyed by
event+outcome, no immediate repeat, and **never written to the log**. This keeps payloads clean and
goldens stable; replay re-picks lines fresh while the numbers stay identical (they come from the
log).

**IN scope:** the two modes, the event model, the math, the TUI, the flavor bank, a sample-folder
README stating the three uses (state machine / save / debug-replay) with the exact Metatron call
behind each.

**OUT of scope:** anything in the kernel (`src/Metatron*` is untouched); none of the NOTs; no
networking, no multiplayer, no persistence format other than the event log.

## Decision 2 - replay-parity self-verification (the auto-correctness oracle)

The sample carries a **deterministic auto-player** (a fixed policy that derives every decision from
the session seed), so an entire session - player choices included - is reproducible from one seed
with **zero human input**. That unlocks large-N automated verification:

- **P1 - fold parity:** the live session's accumulated end-state must equal
  `fold(loggedEvents)`'s end-state. Catches projection/fold bugs.
- **P2 - seed determinism (primary oracle):** replaying from the **seed alone** must regenerate a
  **byte-identical** event stream to the live log (`ReplayOracle` round-trip). Every seed has
  exactly one canonical event stream; any deviation is a real bug. This is what makes thousands of
  unattended runs a trustworthy gate.

Run as a **CsCheck property test at high case counts** in the full (pre-push) gate, plus a
**soak-tier campaign** (`Category=Stress`, `scripts/`) that fuzzes thousands of seeds for an
overnight unattended run. **On any divergence:** emit the failing seed, dump that session's NDJSON
trace to disk, and run `ReplayOracle.AssertEquivalent` for a human-readable **first-divergence
diff** (event index + differing fields) - i.e. **Metatron's own oracle localizes the bug, and the
dumped trace is a deterministic repro.** A fixed handful of seeds are pinned as **committed golden
NDJSON traces + end-state snapshots** and run unchanged on Windows/macOS/Linux, joining the existing
cross-platform determinism witnesses.

Headless is the documented path: `UnprotectedFileKeyProvider` where no OS keyring daemon exists;
rendering is suppressible (`--quiet`) so the campaign runs fast and silent.

## Governance

- Public seams only - the sample drives Metatron exactly as a consumer would; no private leaves.
- No domain types leak into Metatron (the sample is a consumer; the boundary is unaffected).
- RNG is a **seeded, deterministic** pseudo-random generator owned by the sample, and the seed is
  logged - so determinism laws hold even though the sample (unlike the core) is permitted `Console`/
  randomness. `IClock`/`IIdGenerator` are wired in the composition root (part of the lesson).
- Flavor text never enters a payload, fixture, or golden.
- No-skip / no-flaky / green-every-commit applies, same as the rest of the battery.

## Consequences

- (+) A genuinely fun adoption hook aimed at a target audience, demonstrating the three uses end to
  end against a real encrypted store.
- (+) The sample **proves the kernel's determinism claim as a side effect** - replay parity over
  fuzzed sessions is a dogfood that a README sentence can't match.
- (+) Failing sessions are **self-describing repros**: a seed + a trace + a first-divergence diff.
- (−) The sample takes a TUI dependency (Spectre.Console or raw ANSI) - acceptable: it's a sample,
  not the kernel, where the no-dependency rule lives.
- (−) One more surface to keep green in the gate (mitigated: it's deterministic and offline, like
  everything else).

## Note

Decision 2's replay-parity harness is written here as a sample-local concern. If it proves reusable
beyond `dragon-slime` (the property "live state == replayed state over fuzzed input" is generic), it
graduates to its own ADR. Not split now - premature ceremony for one consumer.
