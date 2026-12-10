# ADR-0112: Slime & Sequence pauses after a kill and offers a new game after a death

**Status:** Accepted
**Date:** 2026-12-08
**Builds on:** [ADR-0023](0023-dragon-slime-sample.md) (the sample), [ADR-0111](0111-slime-matches-the-hero-draws-a-difficulty-and-has-a-face.md)
(the slime's faces), [ADR-0109](0109-slime-turn-is-one-batch.md) (a turn is one batch).

## Context

A kill drew the next slime at once, so the player never saw the slime they had beaten. A death drew the fatal turn twice,
with two different jokes, and then dropped the player to the shell with advice to delete the save to play again.

The owner asked for a screen after each kill, with the slime in a dead pose, and for a game-over screen that offers a new
game or quit.

## Decision

- After a kill, play shows a kill screen before the next slime: the killed slime with X eyes, a defeat line ("Brute Lv 1
  defeated: +23 score, +8 XP.") and the SlimeDefeated joke the turn already drew. It waits for a key. Replay shows the
  same screen for the first half of the kill turn's interval, and its turn count does not change.
- The kill screen is built from the state before the kill turn plus the turn's events up to the next spawn. No event,
  payload, RNG draw or golden changes: both screens are drawn from the log.
- A death draws the fatal turn once, then a GAME OVER recap (score, slimes felled, level, turns) with [N]ew game and
  [Q]uit. Q, Escape or the end of input exits 0.
- N starts a fresh game in a new save beside the old one, `<name>-2<ext>`, then `-3`. The name is claimed by creating the
  file with FileMode.CreateNew, so it never overwrites a file and two claims never share a name. A name whose database,
  -wal or -shm path exists is skipped. The old save is never written again. A relaunch of a fallen save names the
  first free name to start a new game on, and the highest-numbered save beside it.
- Play reads keys through one key source that also says whether it may wait: the console only at a terminal, a pipe
  never, a test's scripted source when the test says so. Piped and scripted runs never wait.

## Consequences

- The screens are display only: old saves play, replay and inspect as before, and the determinism goldens are unchanged.
- Tests drive N and Q through a scripted key source instead of a terminal.
- A replay of a game takes as long as before; each kill splits its turn's interval between the kill screen and the turn.
