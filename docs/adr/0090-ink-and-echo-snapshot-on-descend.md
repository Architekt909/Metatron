# ADR-0090 - ink-and-echo: a snapshot on every descent, and the erasure that outranks it

**Status:** Accepted
**Date:** 2026-09-27
**Scope:** the `samples/InkAndEcho` sample only. Nothing in `Metatron`, `Metatron.Sqlite`, `Metatron.Testing` or
`Metatron.Tool` changes - the sample does all of this with what the library already exposes, which is itself the point:
a sample that needed a kernel change to demonstrate a kernel feature would be reporting a gap, not a capability.
**Amends:** three standing "no snapshots" prohibitions in the retired design packs (`docs/plans/ink-and-echo/DESIGN.md`,
`IMPLEMENTATION.md`, `OPUS-PICKUP.md`), each by a dated note rather than a rewrite. **ADR-0080 is not contradicted:**
snapshots are absent from its exclusion list, so this adds a fifth headline capability rather than reversing a
decision. Requested by the owner (issue #77, playtest pass 2 proposal 3).

## Context

Every boot of Ink & Echo folds the whole log. The evaluator's own reading was that this is where an event-sourced
sample usually stops - it demonstrates that replay WORKS and never that replay can be made cheap - so the proposal was
a snapshot on each descent, with the boot fold reading only the current chapter's tail.

**The measurement came first, because the slice's whole case is a number and a bad number argues against the library.**
MEASURED 2026-09-27, five cold folds of the longest pinned campaign (seed 30, 1,878 events, 894 turns) on a real
encrypted SQLite store: **69.2, 71.5, 79.3, 67.7, 67.2 ms**. Had that been single digits, "resumed in 4 ms instead of
9 ms" would have been an argument for deleting the feature, and the honest response would have been to drop the slice.
At 70 ms, folding roughly a chapter's 300 events instead is about 12 ms - a five-fold reduction on a figure worth
printing.

## Decision

**A snapshot is written on each descent, and a shred destroys every snapshot and their key.**

The second half is not prudence, it is compliance. `docs/specs/metatron-crypto-shredding.md` states that a snapshot
embedding a shredded scope's payload **must be rebuilt or rewritten by the consumer**, because Metatron stores the blob
verbatim and outside the key envelope. Ink & Echo's blob unavoidably embeds one: the shred mechanic *requires* the fold
to keep per-chapter provenance so that a later shred can subtract those gains, so the blob necessarily carries the
turn-by-turn position history of the very floor the player is about to erase, and what they did on each of those turns.

And it is the COMMON path, not an edge case: the bot tears out chapter 1 on entering chapter 3, by which time snapshots
exist at the chapter-1 and chapter-2 boundaries. `VaultTests` could not have noticed, because it asserts on events.
Without the purge, the sample's on-stage line - *the vault undoes deletion; nothing undoes a shred* - becomes false.

So: **erasure outranks the cache**, which is the third line in the sample's own register beside *erasure outranks time
travel* and *erasure outranks the map*.

### The five parts, and why each is not optional

1. **`CampaignState` is `ISnapshotable`** over a hand-rolled little-endian codec. Hand-rolled because the blob is a
   contract with nobody - the library never inspects it and a stale one is refused by version rather than migrated -
   and what it must be is BYTE-STABLE, so every collection is sorted explicitly on the way out. Two captures of one
   state must produce identical bytes or a snapshot cannot be compared or reasoned about.
2. **Every field travels**, including four that are deliberately absent from `StateSnapshot()` and would fail quietly:
   `MaxPlayerTurn` and `MaxEchoTurn` (crash recovery reads them to decide which phases of an interrupted turn still
   need running), `ReboundActive` (it selects the WRITE serializer - restore it wrong and the game appends the wrong
   event edition from that moment on) and `FinalPageReached`. The page cache is NOT captured: it is a pure function of
   seed and chapter, so storing it would risk disagreeing with the map the player walked.
3. **The blob is AES-GCM under its own destroyable key.** Three problems, one mechanism: the purge scrubs the live
   database - `PRAGMA secure_delete=ON` means those pages are genuinely zeroed - but cannot reach a vault replica that
   already shipped the frame; the library guards a snapshot's VERSION and not its BYTES, so a flipped byte would
   surface as an exception from the middle of a reader during boot; and the `snapshots` table sits OUTSIDE the tamper
   chain, so the boot Oath cannot speak for a blob at all. A GCM tag answers all three and fails closed, and this
   sample turns that failure into "no snapshot", which the caller already handles by folding from zero.
4. **On a keystore that cannot destroy a key there are no snapshots at all**, and the game says so. The same fail-loud
   stance the Rite already takes on the same keystore: there is no honest way to cache erase-able history where the
   cache cannot be erased.
5. **The `Save` lives in the play loop, never in `TurnEngine`.** The replay oracle, `selfcheck` and every committed
   fixture construct the engine directly, so a `Save` there would make every golden path write snapshots and move every
   fixture. In the play loop they are structurally unable to see one - which is why **no fixture moved in this slice**,
   and why a moving fixture would be the first sign something is in the wrong place.

## Consequences

- **A snapshot appends no event.** The store's save is one upsert into its own table, so no sequence shifts and the
  frame goldens cannot legitimately change.
- **The sample checks `ThroughSequence <= head` itself.** The library's gap guard cannot fire on this path: with no
  explicit through-sequence its condition is unreachable, so a blob claiming sequence 500 over a head of 400 would
  restore, fold an empty tail and report a position that never happened - reachable through a torn vault restore, or an
  older database dropped beside a newer vault.
- **`replay` and `inspect` still fold cold, deliberately**, and both say so at the call site. One test pins that the
  replay output claims nothing is cached; keeping them cold is what makes the boot number meaningful by contrast.
- **`StateVersion` must be bumped by hand** when the blob's shape or the fold's logic changes, and no test can enforce
  remembering. The list of what counts lives in a comment at the constant, which is the only place it can live.
- **The acceptance criterion is event-stream equality, not state-string equality.** Four fields sit outside
  `StateSnapshot()`, so a blob that dropped the Echo's replay cursor, the position history, `InkTakenAt` or
  `ChapterEnteredTurn` would pass a snapshot-string comparison and still break the Echo's targeting, the ink economy
  and the trail on the next boot. The bot reads every one of them, so continuing a run from a restored snapshot and
  comparing what it WRITES is the assertion that catches all four.

## Alternatives considered

- **The narrow version** - a snapshot, a parity test and one printed number, with the purge left out. Rejected: it
  ships out of compliance with the library's own crypto-shredding contract on the common path, and the honest choice at
  that point is to defer the slice rather than file the hole.
- **Dropping the slice on the measurement.** Genuinely on the table, and the reason the measurement came before the
  spec. 70 ms cleared it.
- **Truncating or archiving the log** once a snapshot exists. Out of scope and probably always wrong here: the log is
  the save, and the sample's whole argument is that the cache is disposable while the log is not.
- **Encrypting inside `CaptureState`** rather than in a store decorator. Rejected: it would put key handling inside a
  projection, and `Replayer.RebuildFromSnapshot` hands `RestoreState` the stored bytes directly - so the seam that
  works is a decorator over the port, which is also the more honest demonstration.
