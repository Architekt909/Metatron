# ADR-0015 - Metatron: in-process event notification (IEventNotifier)

**Status:** Accepted
**Date:** 2026-06-11
**Builds on:** ADR-0002 (sink discipline - notification must never make appends throw or block),
ADR-0008 (catch-up pump - the natural subscriber). Roadmap Tier 2 #8.

## Context
Code that wants to react to new events currently has two options: poll the log ("anything past
sequence N yet?") or rebuild on startup only. Consumers are MCP servers that capture events while
serving reads; their projections go stale between polls. Every mainstream event-sourcing tool has
a subscription story, and its absence is visible - but the full version (cross-process pub/sub,
catch-up subscriptions over the network) is server-product territory and explicitly NOT Metatron
(roadmap NOTs: embedded is the identity).

## Decision
The deliberately minimal version: an in-process **`IEventNotifier`** - "the log advanced past
sequence N" - raised after a successful durable append.
- Carries the new head sequence only (subscribers fetch events themselves via `ReadFrom`; no event
  payloads flow through the notifier, so there is no second delivery path to keep consistent).
- Fire-and-forget with respect to the writer: a slow or throwing subscriber must never block or
  fail an append (same discipline as ADR-0002's sink). Dispatch mechanics (sync callback vs.
  channel-drained) decided at spec time.
- Wired into the write path(s) - store, synchronized writer, channel sink - uniformly, with an
  obvious composition point for `CatchUpPump` (ADR-0008): notify → pump catches up → projections
  current without polling.
- **In-process only.** No cross-process signaling, no network, no durable subscriptions. A consumer
  needing those builds them on top.

**Versioning:** additive → minor bump on landing.

## Consequences
- (+) Projections and MCP read surfaces stay current without poll loops; pairs with ADR-0008 into
  a complete "projections that keep themselves up to date" story.
- (+) Keeps Metatron honest about scope: the smallest primitive that removes polling, nothing
  resembling a message bus.
- (−) One more seam on the hot append path; the no-block/no-throw contract must be property-tested
  (a hostile subscriber cannot affect durability or latency - measured, per the hot-path rule).
- (−) "Why not full subscriptions?" will be the most-asked open-source question; this ADR is the
  recorded answer (embedded kernel; the notifier + pump compose into catch-up).
