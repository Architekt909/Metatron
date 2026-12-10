# ADR-0089 - ink-and-echo: a second pursuer whose offset tightens, derived from the fold rather than recorded

**Status:** Accepted
**Date:** 2026-09-27
**Supersedes (in part):** ADR-0080's difficulty model - "the Echo's lag stays a constant 12 turns, and difficulty
ramps by making chapters larger, mazier" - which described a SINGLE pursuer and a purely spatial ramp. The rest of
ADR-0080 stands unchanged, including the Echo itself, its twelve-turn lag, its replay cursor, the snare, the paradox
and every exclusion on its list. **Scope:** the `samples/InkAndEcho` sample only. Nothing in `Metatron`,
`Metatron.Sqlite`, `Metatron.Testing` or `Metatron.Tool` changes. Requested by the owner (issue #77, playtest pass 2
proposal 3) after a persona playtest reported that the middle chapters lose their pressure.

## Context

Ink & Echo's pressure comes from one pursuer replaying your own event stream twelve turns behind you. ADR-0080 chose
to keep that lag CONSTANT and to ramp difficulty spatially - bigger, mazier chapters with more gate choreography -
and said so in `GameRules`' own header. The playtest measured the consequence: once a player understands the twelve-turn
rule, the later chapters are larger but not tenser, because the threat model never changes. The owner's decision was a
SECOND pursuer, further back but closing: offset 24 at the start, two fewer each descent, floor 14.

He was explicit about two things. It kills **exactly like the first** - *"I don't think adding new rules is the way to
go. Let's just keep it simple"* - and he rejected the variant where a second pursuer herds the player into a corner,
on the grounds that being stuck in a shrinking space is not fun, it is a reason to quit.

## Decision

**The second pursuer is a SHADOW derived from the fold, not a second recorder.**

Where it stands at turn N is where the player stood at turn N minus the chapter's offset -
`ScribeProjection.ShadowAt(turn)`, reading the position history the fold already keeps. It has:

- no event `kind` and no stream,
- no replay cursor,
- no stored state of its own, and therefore nothing in the compared state snapshot,
- no snare, no paradox, no stall, and no crash-recovery path.

It kills by the existing `run.ended` / `caught` ending, appended exactly once per run.

**The offset schedule** is `max(14, 24 - 2 × (chapter - 1))` - 24, 22, 20, 18, 16, 14 - starting at exactly twice the
Echo's lag so the two are never the same threat, and floored at 14 so the shadow never crowds the Echo.

**The two pursuers are DIFFERENT CONTRACTS, stated rather than blurred.** The Echo *replays* your history, turn for
turn, skipping nothing - which is why a snare can hold its cursor and why a paradox is meaningful for it. The shadow
does not replay: it *stands where you stood*, and when the offset tightens on a descent it skips the turns the
tightening passes over. A shadow is not a recording.

## Why derived rather than recorded

The obvious design is a second `EchoProjection` instance with its own stream and its own close event per turn. A
blast-radius investigation of that shape found five significant costs. The derived shadow pays none of them:

| Cost of a second recorder | Under a derived shadow |
|---|---|
| `TurnEngine.Resume()` carries ONE `MaxEchoTurn` scalar and cannot express "one pursuer's close landed, the other's did not". 120 crash-recovery assertions demand byte-identical recovery from exactly that state. | There is no second phase to half-finish. |
| Both pursuers replaying an interaction on one object stream in the same turn collide twice over: one idempotency key, so the second append is silently deduped into a no-op; and one pre-batch expected-version token, so the first write makes the second stale and raises a paradox the player did not cause. | A shadow occupies a tile. It never acts, so it never appends and never contests a version. |
| A save written before the change folds the new cursor to zero, parking the second pursuer on the first page forever - silent wrongness, not a crash. | Nothing accumulates, so there is nothing to be behind. An old save computes the same shadow as a new one. |
| The far pursuer's state would have to enter `StateSnapshot()`, because it decides life and death and a fold divergence must not be invisible to the replay oracle - moving eight committed fixtures for the state string alone. | It stores nothing to compare. What drives it is folded state already, and the death it causes is an event the oracle compares. |
| A pursuer reading deep history could target a crypto-shredded chapter, re-opening the class of crash the shred recompute guard exists for. | It reads only turns STRICTLY AFTER this chapter was entered, which are all on the current chapter's stream, and only a FINISHED chapter can be shredded - so it never reads a torn-out page. The word "strictly" is load-bearing: the ENTRY turn's events belong to the PREVIOUS chapter's stream, which a player in chapter 2 may legally shred, and the first implementation admitted that turn. See the correction note below. |

That last row carries a consequence worth naming, because it is the one that would have been a real defect: a live
fold keeps position history it has already folded, while a cold refold of a shredded log never folds those events. So
**anything reading a shredded chapter's history would answer differently on the two paths, and P1 fold parity - the
property this whole sample exists to demonstrate - would break.** The shadow is safe from that by construction, and a
test pins it.

## Consequences

- **The sample's headline sentence changes.** "The Echo is you, twelve turns behind" is now true of one of two
  pursuers, and every shipped surface that said it is scoped to the Echo or made true of both.
- **Gameplay changes, so the recorded fixtures change** - MEASURED at three, not the seven first predicted.

> **Correction, 2026-09-27, before this ADR shipped.** The first implementation read `reading < ChapterEnteredTurn`,
> admitting the entry turn - whose position-history entry is where `ScribeDescended` left the scribe, i.e. the OLD
> floor's stairs tile. So on every descent the shadow stood on a coordinate from the previous maze, and the pre-push
> review MEASURED that this, not a harder game, is what killed the player on the committed seed-6 trace. It also
> broke the parity argument in the table above, because the entry turn's events sit on a shreddable stream. The bound
> is now strictly after the entry turn. `PageRenderer` already bounded the visible trail the same way, for the same
> reason, after an earlier review - which is the more useful lesson: the trap was documented and I did not mirror it.
- **The bot's avoidance becomes a ladder** - avoid both, else avoid the nearer, else step direct. With one threat tile
  a single detour sufficed; with two, falling straight from "avoid both" to "avoid nothing" would raise the death rate
  for no design reason and drag every outcome-pinned assertion with it.
- **The shadow is drawn as `E` in `Red`**, the dim twin of the Echo's `BrightRed`. The terminal kit emits foreground
  SGR codes only and has no faint attribute, so "dim" can only mean a colour; `Gray` already means a wall, a trail and
  a stalled Echo. The brighter pursuer draws on top, so a death frame answers "what killed me".
- **The HUD gains three characters, not a row.** The panel body is 19 rows and already renders 20 content lines, so a
  new line would silently drop the legend row that is the only place a plain-text frame says "Echo".
- **The floor of 14 is the fairness dial.** A deterministic pincer in a one-wide corridor is the genuine risk and it
  is unmeasured; raising the floor is a tuning change inside this ADR, not a redesign.

## Alternatives considered

- **A second recorder with its own stream** - the shape the investigation assumed. Rejected on the five costs above.
  It would also have needed either a new `kind` (permanent, by ADR-0001) or a reused kind on a new stream.
- **A second death rule** - "it does something different to you". Rejected by the owner directly.
- **The crowding variant** (the second pursuer shrinks your usable space). Rejected by the owner: being stuck in a
  tiny area is a reason to stop playing.
- **Tightening the EXISTING Echo's lag instead.** Rejected: the Echo's exact replay is the sample's demonstration of
  replay-to-sequence, and a lag that varies would make its cursor a moving target for no teaching benefit.
- **A forecast for the shadow**, like the Habit lens draws for the Echo. Not decided here: one forecast is drawn at the
  Echo's horizon and `:` is reserved to it by two tests, so a second forecast needs a glyph the game has not got.
