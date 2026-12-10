# ADR-0080 - ink-and-echo: a second flagship sample + a shared sample game kit

**Status:** Accepted (Decision 1's difficulty model, a single pursuer at a constant twelve-turn lag, is **superseded in part by ADR-0089**)
**Date:** 2026-07-13
**Scope note:** Lives in `samples/` (`samples/InkAndEcho` + `samples/MetatronGameKit`), both `IsPackable=false`,
`MetatronStrict=true`, listed in `Metatron.slnx`. Not shipped as NuGet packages. Adoption surface in the
ADR-0016/ADR-0023 lineage; uses **only Metatron's public ports**. Original fiction throughout - no
trademarked name ships. Implementation is **pack-driven**: the full contract lives in
`docs/plans/ink-and-echo/` (design, implementation, testing, tour script), written for a fresh
implementing session to execute without re-deriving decisions.

## Context

DragonSlime (ADR-0023) demonstrated the foundation trio - state-is-a-fold, the-log-is-the-save,
replay-is-a-debugger - and froze in time around version 0.13. The library has since shipped its most
demonstrable capabilities: the tamper-evident chain and its verify surface (ADR-0017/0025/0052),
crypto-shredding with propagating revocation (ADR-0018/0061), durable physical replication with
restore-on-boot (ADR-0029 family), replay-to-sequence maturity (ADR-0009/0047), upcasting (ADR-0010),
expected-version appends (ADR-0013/0033), idempotency keys (ADR-0066), and atomic batches (ADR-0056).
None of these appear in any game-shaped sample, and game developers - the audience least likely to pick
up "a cryptography-heavy event-sourcing library" unprompted - are exactly the audience these features
read as superpowers to, *when they are mechanics instead of bullet points*.

A twelve-persona design panel, an adversarial critique pass, and an owner refinement round produced two
games. The owner green-lit **both, sequenced**: `Ink & Echo` first, `Tide & Tender` second
(its refined design is preserved at full fidelity in `docs/plans/tide-and-tender/DESIGN-DOSSIER.md`
and will get its own ADR + pack when its turn comes). The two share substantial terminal/composition
infrastructure, which motivates the kit decision below.

## Decision 1 - the sample (`Ink & Echo`)

> **Corrected 2026-09-27 - see ADR-0089.** This decision's DIFFICULTY MODEL (one pursuer, a constant twelve-turn lag,
> a purely spatial ramp) is superseded in part: the sample now also carries a SECOND pursuer, a shadow derived from the
> fold whose offset tightens by two turns per chapter from 24 down to a floor of 14. The Echo described below is
> unchanged - same lag, same exact replay, same cursor, same snare - and every exclusion on this ADR's list stands.
> A pointer, not a rewrite: a decision is never edited in place here.

A turn-based terminal chase-puzzle where **the library is the antagonist**: every player move is
appended to an encrypted store, and the pursuing **Echo replays the player's own event stream twelve
turns behind** - a pure fold, not an AI. The player's one power over the past is real: **shredding a
chapter** is `Maintenance.ShredStreamKey` on that chapter's streams, blinding the Echo through the gap
at the cost of that chapter's gains un-happening (fold rules honor tombstones). Around that spine, each
shipped mechanic is a shipped feature:

- **Paradox Snare** - the Echo is a genuine second writer: its contested world-object appends use
  expected-version and a manufactured `ConcurrencyException` renders as an ink-blot stall (optimistic
  concurrency, weaponized by the player).
- **Margin Lenses** - purchasable projections registered mid-run and rebuilt over the whole existing
  log (retroactive views in one `Replayer.Rebuild` call).
- **The Rebinding** - a mid-campaign event-shape revision (`RegisterRevision` + `RegisterUpcaster`);
  old chapters keep folding, upcast at read.
- **The Archivist's vault** - a `FileSystemReplicationSink`; the tour deletes the save on stage and
  restore-on-boot resurrects it. A previously shredded chapter **stays tombstoned in the restored
  copy** - erasure outranks the vault.
- **The Ledger Oath** - boot-time `VerifyIntegrity()`/`VerifyHead()` spoken as the book itself; the
  tour's hex-edit is caught and named by its exact diverging sequence, in-game and by `metatron verify`
  (exit code 3) alike.
- **The ending** - a choice between walking away and `RevokeScopeKey` (propagating erasure). On a
  keystore-less machine the revocation path throws `RevocationNotSupportedException` and the game
  **adapts the ending honestly** - the library's fail-loud rule, made diegetic.

Maps come from a bespoke **Bookbinder** generator (~300 tutorial-commented lines: braided maze +
stamped chambers + BFS-validated key/door and plate/gate placement, seeded SplitMix64). **Deliberately
excluded:** the owner's external [internal project] layout kernel (code bloat that would distract from the
Metatron teaching), field-of-view, pathfinding, combat, and backwards live rewind (the past here only
moves forward, wearing the player's shoes).

**Comment mandate (owner):** tutorial-grade comments on every non-obvious algorithm, written for
readers who are neither game developers nor event-sourcing practitioners; skip only the
definitely-obvious. The code is the textbook.

## Decision 2 - the shared kit (`samples/MetatronGameKit`)

`Ink & Echo` and the forthcoming `Tide & Tender` share a terminal stack, composition plumbing, and a
selfcheck harness shape. That shared code becomes a small `internal` class library in `samples/`:
ANSI rendering + sanitization + plain-text degradation, the input loop (interactive and scripted
stdin), the SplitMix64 seeded RNG, keystore selection (OS providers with a loud non-revocable
fallback), the encrypted-store builder, the boot-Oath banner, CLI verb plumbing, and the seed-campaign
selfcheck skeleton. **Extraction rule:** only what *both* games actually use; events, engines,
projections, generators, and fiction stay per-game. The name is deliberately fiction-neutral -
infrastructure is not product.

**DragonSlime is not retrofitted.** Its four consul rounds of adversarial coverage, its test battery,
and its goldens pin the exact code that exists; its self-containedness is itself the lesson its TOUR
teaches (copy one folder and go). The kit **copies** DragonSlime's proven code with attribution
comments instead of moving it. This is a standing instruction: do not "helpfully" refactor DragonSlime
onto the kit.

## Governance

- Public seams only; no domain types leak into the kernel (`src/Metatron*` untouched).
- The sample tiers now read: numbered samples (one feature each) → DragonSlime (the self-contained
  consumer) → MetatronGameKit + the two games (a multi-game consumer codebase). Each tier's lesson is distinct;
  none replaces another.
- Determinism laws hold as in ADR-0023: seeded sample-owned RNG, `IClock`/`IIdGenerator` wired in
  composition, flavor text never enters a payload, replay-parity + golden traces + soak campaign, and
  the shredded-stream tombstone is part of the deterministic fold contract
  (`ShreddedPayload.IsShredded` before any typed deserialization, in every projection).
- The Echo (and every future sample "co-writer") derives purely from seed + log, or the replay oracle
  and the fiction both die.
- No-skip / no-flaky / green-every-commit; `run-samples.ps1` continues to exclude capstones.
- Samples are never packaged: no version bump, no publish rides this ADR or the sample commits.

## Consequences

- (+) The four headline capabilities (chain verify, crypto-shred/revoke, replication restore,
  time travel) become *mechanics a player retells*, not claims a README makes.
- (+) The pack-driven model (`docs/plans/`) separates frontier design from implementation labor and
  survives session boundaries; the implementing session inherits verified API signatures with
  source-line citations instead of re-deriving them.
- (+) The kit makes the second game start warm, without touching the first sample's audit record.
- (−) Two new projects + a kit widen the strict-build surface (mitigated: deterministic, offline,
  same gates as everything else).
- (−) A shared kit can drift toward framework-hood; the extraction rule and the per-game boundary in
  `docs/plans/ink-and-echo/IMPLEMENTATION.md` are the guardrail.

## Note

`Tide & Tender` intentionally ships **no ADR yet**: its dossier is design-frozen, but its
implementation decisions (and any kit additions it forces) belong to its own ADR at build time, with
the lessons of this build in hand.
