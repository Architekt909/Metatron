# ADR-0107: Slime & Sequence: the critical strike grows with the hero's level, and its damage varies

**Status:** Accepted
**Date:** 2026-12-08
**Supersedes:** the critical-strike rule in [ADR-0023](0023-dragon-slime-sample.md) ("a 35% gamble at ×2.0, else ×0.5").
The rest of ADR-0023 stands.

## Context

ADR-0023 made the critical strike a flat 35% gamble at ×2.0, else a glance at ×0.5. Its average is
0.35 × 2 + 0.65 × 0.5 = 1.025 times a plain attack, so a player loses nothing by pressing crit every turn, and the
choice between attack and crit means nothing. The maintainer found this on replaying the game and ruled that the odds
grow with the hero's level and that a crit's damage varies.

## Decision

- The crit chance is a pure function of the hero's level, `GameRules.CritChance(level)`: 30% at level 1, one point
  more per level, capped at 50%. A crit then averages 0.95 times an attack at level 1, about the same at level 5, and
  1.25 times at the cap, so an attack is the steady choice early and the crit becomes the payoff of levelling.
- A successful crit multiplies the rolled damage by a value drawn from 1.8 to 2.2 (`CritMultiplierMin`,
  `CritMultiplierMax`). A failed crit still glances at ×0.5; a plain attack is unchanged.
- The extra draw happens only on a successful crit, after the chance draw, so a plain attack and a failed crit draw
  exactly what they drew before.
- The variance is on the damage, not on the chance: a chance drawn from a range around its value gives the same odds
  over every swing, so a player could never see it.

## Consequences

- Saved games replay unchanged: `hero.acted` records the resolved damage, and the fold subtracts it without an RNG
  (ADR-0023's granularity law).
- The seed-1 determinism golden is re-recorded, because its one successful crit now draws the multiplier; the seeds
  without a successful crit are unchanged.
- The game's balance changes for new runs only.
