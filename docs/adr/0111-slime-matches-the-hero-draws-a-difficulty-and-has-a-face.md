# ADR-0111: Slime & Sequence matches the slime to the hero, draws its difficulty, and gives it a face

**Status:** Accepted
**Date:** 2026-12-08
**Supersedes:** the kill-score formula in [ADR-0023](0023-dragon-slime-sample.md) (":47-48, Score `+= round(10 ·
monsterLevel²)`").
**Builds on:** [ADR-0010](0010-upcasting-event-revisions.md) (a changed shape gets a suffixed kind and an upcaster on
read), [ADR-0107](0107-slime-crit-grows-with-level.md) (an RNG draw added on purpose; old saves kept by their recorded
outcomes), [ADR-0109](0109-slime-turn-is-one-batch.md) (a turn is one batch).

## Context

The Nth slime of a game was level N. The hero fell behind, so a level-4 hero met a level-7 slime and most games ended
after 7 kills. Each slime's look was a random draw of eyes, mouth, colour and size that changed nothing in play.

The owner asked for three things: the slime's level follows the hero's; each slime is Easy, Normal or Hard, with its own
stats, name, colour and art; and its face shows what just happened that turn, in play and in replay.

## Decision

- A spawned slime's level is the hero's level at the spawn, after that turn's level-ups.
- Each spawn draws one number for its difficulty: Easy "Dribble" 30%, Normal "Slime" 50%, Hard "Brute" 20%. The
  difficulty scales the slime's HP, its attack, and the XP and score of its kill: Easy x0.75 HP, x0.80 attack, x0.75
  reward; Hard x1.30 HP, x1.25 attack, x1.5 reward; Normal x1. Each factor applies to the unrounded value, rounded once.
  The kill score is the old formula with the streak multiplier, times the reward factor.
- The spawn is a new kind, `slime.spawned.v2` `{slimeLevel, hp, difficulty}`, with the difficulty stored as its name.
  `slime.spawned` stays readable as a revision: an upcaster turns it into v2 with difficulty Normal on read, and the
  bytes on disk never change. Every payload of the game is written and read through one frozen `EventKindRegistry`
  serializer. Every event keeps schema version 1.
- The face is chosen from the turn's events and the state after it, with no random draw: a won crit, then below a
  quarter of max HP (strict), then the slime hitting the hero, then a hit, then a weak hit, else resting. A turn that
  spawns a slime shows the new slime resting. Each difficulty keeps its own silhouette, colour and name, and the face
  supplies its eyes and mouth; Dribble shows the eyes only (owner, decision #40786).

## Consequences

- Games last longer: over seeds 1-2000, kills p10/p50/p90 are 13/16/18 (before: 6/7/8), and the hero dies at level 6
  (median). Every seed still ends in a death. Hard slimes are 20% of spawns and 32% of deaths.
- New games differ from old ones on the same seed: the three determinism traces are re-recorded on purpose, and copies
  of the old traces stay as the old-save fixture.
- The large-slime narration line is deleted: only an opening frame could show it, and an opening slime was never large.
