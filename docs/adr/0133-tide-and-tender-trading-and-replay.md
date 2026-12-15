# ADR-0133 | Tide & Tender records a trading voyage as a replayable save

**Status:** Proposed

**Date:** 2026-12-14

**Builds on:** [ADR-0080](0080-ink-and-echo-sample.md), the shared sample game kit

**Would amend:** ADR-0080, decision 2, only for reusable terminal controls

## Context

In Tide & Tender a captain inherits a ship, a hold full of rum and a debt. The captain can sell
at the current port, sail on the strength of an old quote or split the cargo. Each trip ends at
another market. A player should be able to explain a loss by revisiting the information and
choices available when the ship sailed.

One purchase can take several screens and one world turn. A crossing can take several turns on
one screen. Saving only the latest balances loses the decision. Keeping only end-of-turn frames
also loses the quote a player saw and declined.

## Decision

1. Build an unpackaged terminal sample in `samples/TideAndTender` using the public Metatron
   interfaces and the internal MetatronGameKit. Keep the economy, event vocabulary, projections,
   game screens and fiction in the sample. Leave DragonSlime self-contained.
2. Make the first playable unit a repeatable trip. Inspect the market, choose a quantity, see
   the proceeds or cost of the entire order, confirm or cancel, choose a port, cross, sell and
   trade again. Label a remote report with its age and the quantity it covered. The local
   offer stays firm during inspection. Settle the displayed total before advancing the
   market. Reject a stale command without a trade or tick and ask before accepting new terms.
3. Separate log sequence, world turn and completed voyage. Persist each meaningful input action,
   including free inspection and cancellation. Record the action and its immediate consequences
   together through the durable writer. Present committed results only. A failed write cannot
   spend cash, move cargo or advance time in the displayed state. Resume longer crossings from
   committed progress, even after an interruption.
4. Use the same input handling, rules and screen composition for keyboard and scripted play.
   Rebuild game state and visible decisions from the ordered record. Step replay at action and
   world boundaries. Keep domain time in the payload. Record semantic choices and their results,
   leaving localized prose, terminal escapes and cosmetic animation frames to the renderer.
5. Use the kit's existing input, encrypted store, integrity checks, seeded randomness and replay
   facilities. Allow a small, fiction-neutral terminal control with demonstrated reuse on
   multiple game screens to enter the kit before a second game needs it. This relaxes the
   two-game extraction rule for controls only. Keep the decision to advance time in the game.

## Alternatives and consequences

A separate demonstration engine would make the first voyage cheap to stage and expensive to
trust. A script has to exercise the path the player uses. A full terminal framework would make
the library lesson harder to follow. Share only concrete components, such as a choice dialog
or a progress display with a readable plain-text form.

Free actions increase the number of events. In return, a developer can step back to the exact
quantity that was previewed before a cancellation. Skipping an animation must leave the same
arrival, encounters, debt and result on screen. A save reopened between legs of a journey must
never buy the cargo or settle the sale twice.
