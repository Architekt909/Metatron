# ADR-0116: a write refuses a log whose head anchor does not name its head

**Status:** Accepted · **Superseded in part by [ADR-0119](0119-a-keyed-store-vouches-only-for-what-its-chain-key-signed.md)** (a keyed store vouches only for what its chain key signed)
**Date:** 2026-12-09
**Supersedes in part:** [ADR-0025](0025-tamper-evident-head-anchor.md): its "Adoption" sentence that a database with no
anchor row skips the anchor check, for writes, and its claim that the anchor detects tail loss from a power loss or a
torn write. The rest of ADR-0025 stands.

## Context

The head anchor (`chain_head`, ADR-0025) records the newest event's sequence and hash, so `VerifyIntegrity`,
`VerifyHead` and `metatron verify` see a tail deleted outside the store. Up to 0.55.6, every write replaced the anchor
with one for the head it found, without comparing the old anchor with that head. After the newest rows were deleted
outside the store, the next append anchored the shorter head, and every check passed from then on. Deleting the
anchor row together with the tail did the same, because a log with no anchor row skipped the check (ADR-0025,
"Adoption"). No key was needed: deleting rows was enough.

ADR-0025 also said that, even unkeyed, the anchor detects "accidental tail loss (power-loss WAL truncation, torn
write)". It does not. A write stores its events and its anchor in one transaction, and SQLite recovers a WAL only up to
its last whole committed transaction. A commit that a power loss or a torn write takes away takes its anchor with it,
so the anchor still names the surviving head. Cutting the last two commits out of a WAL left 3 of 5 acknowledged
appends, and `VerifyHead` reported Intact at head 3.

## Decision

1. **A write compares the anchor with the head before it writes.** An append in every shape, a payload rewrite and a
   truncation that removes events run `VerifyHead`'s anchor rule inside their own transaction, before they replace the
   anchor. When the anchor does not name the committed head, the write throws `StoreChainMismatchException` with
   `VerifyHead`'s sentence and rolls back: no event is written and the anchor is unchanged. A store's memory of the
   last head it verified skips only the link recompute, never this comparison.
2. **A non-empty log with no anchor row refuses writes.** An empty log is anchored by its first write. A log older than
   the anchor is anchored when a store opens it, before any write (migration #8 seeding and adoption, unchanged).
   `Maintenance.RechainLog` is not refused: it is the deliberate way to accept a log as it stands.
3. **The anchor is not a guard against power loss, and the documents say so.** What keeps an acknowledged append
   through a power loss is the durability setting: the default `synchronous=FULL` (with `FullFsync` on macOS) syncs
   each commit before `Append` returns. A store set to `Normal` can lose its newest commits whole, and nothing
   detects it.

## Why

- ADR-0025 promises that a tail deleted outside the store is caught, and that someone without the chain key cannot
  forge an anchor for the shorter log. An append that re-anchored the shorter log did that for them at the next write.
- The anchor does not prove that a log is the newest one: a whole older copy of the file carries a valid anchor for
  its own head and verifies.
- `VerifyHead` already holds the rule, and `VerifyIntegrity` already fails closed on a non-empty log with no anchor row
  (ADR-0052). A write that applies the same rule makes the write path agree with the checks.
- A false sentence about power loss in a shipped document misleads a reader choosing a durability level.

## Consequences

- A write over a cut tail now fails loudly instead of hiding the cut. The operator copies the file aside, compares it with
  the newest backup restored to a new path, or accepts the log as it stands with `RechainLog`.
- A log whose rows all predate the chain, adopted under one chain configuration and then opened under another, is now
  refused by the anchor at its next write. `RechainLog` is the procedure for changing a log's chain key.
- Each write costs one more point query on `chain_head` and one head-anchor MAC, on a memory hit and a miss alike.
- Someone holding the chain key can still re-anchor a shorter log, as ADR-0025 and ADR-0017 state.

## Executable proof

`tests/Metatron.Tests/HeadAnchorWriteRefusalTests.cs`: each append shape over a deleted tail is refused, keyed and
unkeyed, with nothing written; a non-empty log with no anchor row refuses an append until `RechainLog`; two store
instances on one file append in turn; and the maintenance writes still re-anchor a whole log.
