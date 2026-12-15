# ADR-0134 | Each trading house learns from its own observations

**Status:** Proposed

**Date:** 2026-12-14

**Builds on:** [ADR-0133](0133-tide-and-tender-trading-and-replay.md)

## Context

A price spike attracts merchants. The first shipments satisfy demand and late arrivals can
lose money. If every merchant can inspect the entire save, all of them learn the new price
at once. Reports, exploration and the player's attempts to read a rival's behavior lose
their value. A successor should inherit the firm's experience, including its mistakes.

## Decision

1. Represent business facts with stable event kinds and typed, versioned payloads. The same
   kind describes a trade by any captain. Put the actor, side, port, commodity, quantity,
   total and world turn in the payload. Keep tentative quotes and navigation separate from
   executed trades. A kind identifies the fact. It grants no right to observe it.
2. Resolve what each observer could see. A public purchase may reveal buyer and quantity
   while leaving the destination and private balance unknown. Deliver reports with source,
   observation time and receipt time. Link them to their origin without granting access to
   hidden fields. Preserve receipt order, even for conflicting or delayed reports.
3. Use deterministic projections to maintain the knowledge of each company. Expose only that
   company's observations and its own resources to its decision logic. Advance projection
   positions through irrelevant records too. An heir retains dated observations while a new
   temperament can change the decision made from them.
4. Let the simulation make subsequent decisions at defined opportunities. A projection reads
   facts and has no authority to append events. Bound immediate effects and order them
   deterministically. A delivery can change prices now. A merchant who hears about the change
   later acts on a later decision. Replay reads the committed outcomes without issuing new orders.
5. Build the player's news, historical intelligence and estimates of trade traffic from the
   same observation rules. Distinguish a witnessed sale, a report and an inference. Keep an
   unrestricted view of the world separate for development. A shared correlation identifier
   helps locate records but does not by itself prove causation.

## Example

On turn 12 a captain buys grain. One firm sees the loading. A second receives a report on
turn 15. A third never hears about it. Rebuilding turn 14 must produce knowledge of that sale
only for the buyer and the witness. Changing a private quote preview must leave all three
rivals' decisions unchanged. Seeing a pattern of purchases before shortages may eventually
lead a rival to follow the buyer, at its own risk.

## Alternatives and consequences

One global price map is simple and leaks hidden knowledge. A chain of callbacks that appends
new facts from projections can generate the same trade again during replay. Separating
observation, inference and action costs more state per firm, but makes it possible to explain
why two captains left the same harbor in opposite directions. The first trading loop needs
only its own actions, the market and dated reports. Rival strategy can follow later.
