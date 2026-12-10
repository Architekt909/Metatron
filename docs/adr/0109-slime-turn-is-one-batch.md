# ADR-0109: Slime & Sequence writes each turn as one batch, and a turn's events name the turn before as their cause

**Status:** Accepted
**Date:** 2026-12-08
**Supersedes:** the causation rule in [ADR-0023](0023-dragon-slime-sample.md) (":36, `causationId =` the prior event's
id"), and with it the envelope convention that line (:35) says the event model follows.

## Context

The game wrote each event of a turn with its own append. A process killed between two appends left a save in a state
no turn produces: a dead hero who could still act, a slime killed twice and scored twice, or a free action. Ink & Echo
had the same fault in its opening and cured it with one batch append (PR #155).

A batch cannot keep ADR-0023's causation rule. The store stamps each event's id during the append, so inside one batch
no event can name the event before it.

## Decision

- The opening and each turn are written by ONE `Append` of all their events. The store commits a batch whole or not at
  all, so a crash leaves the save at the turn's start or its end.
- The engine decides a turn on a working copy of the state: it folds each event into the copy as it adds it, so every
  later step of the turn sees the events before it. The live state is the fold of the events the store returned.
- Every event of a batch names, as its `CausationId`, the last event of the batch this engine wrote before it. The
  opening batch names none. After a resume, the first batch names the id its caller passes to `ResumeFrom`. Two games
  played on one save at the same time each name their own engine's last batch, not the other's.
- This narrows what a cause means here: the event that the turn as a whole followed, not the event that directly
  triggered this one (`EventData.CausationId`, ADR-0011). Ink & Echo's plan chose the same rule for the same reason
  (docs/plans/ink-and-echo/IMPLEMENTATION.md:121-122).

## Consequences

- Saves written before this change keep their per-event chain and open, fold and replay unchanged: the fold, `replay`
  and `inspect` never read `CausationId`. Only `selfcheck` compares it, between two fresh runs of the same seed, never
  in a save.
- A save already holding half a turn stays as it is. Repairing one on open was left out on purpose: replay and inspect
  would then show turns that no player played.
- The three determinism traces are re-recorded on purpose. Only `CausationId` values change; ids, sequences, kinds,
  payloads, order and the state files stay the same.
- A test can now reach the turn cap: the engine takes its maximum turn count as an argument, which defaults to
  `GameRules.MaxTurns`.
