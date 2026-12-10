# ADR-0025 - Metatron: tamper-evident head anchor (close the tail-truncation gap)

**Status:** Accepted · **Superseded in part by [ADR-0116](0116-a-write-refuses-a-log-whose-head-anchor-does-not-name-its-head.md)** (a log with no anchor row refuses writes; the anchor does not detect a commit lost whole to power loss) · **see ADR-0032** (cross-process-safe append - the committed-head read under · **Superseded in part by [ADR-0119](0119-a-keyed-store-vouches-only-for-what-its-chain-key-signed.md)** (a keyed store vouches only for what its chain key signed)
`BEGIN IMMEDIATE` on which this ADR's "same critical section" head-anchor guarantee rests across OS processes)
**Date:** 2026-06-15
**Amends:** ADR-0017 (tamper-evident hash chain) - specifically its deliberately-scoped-out "external
anchoring" consequence (see ADR-0017 §Consequences, last bullet). ADR-0017 stands in full; this ADR adds
an **in-database head commitment**, not an external/distributed anchor.
**Builds on:** ADR-0001 (append-only; the log is the source of truth), ADR-0007 (the maintenance door - the
only sanctioned mutations), ADR-0012 (the synchronized writer gate).

## Context
ADR-0017's chain is **backward-linked**: each row's hash digests (the previous row's hash + this row's
canonical bytes). That makes any edit to a retained row, and any deletion of an *interior* row, break every
recomputation from that point forward - `VerifyIntegrity()` localizes it exactly.

But a backward chain has one structural blind spot, confirmed by the pre-release audit (finding A2/F1, three
independent personas): **tail truncation is invisible.** Deleting the newest N rows leaves a shorter chain
that is still perfectly self-consistent - rows `1..M` recompute cleanly because the dropped rows were never
referenced by any surviving row. Nothing committed records the log's *true* head, so `VerifyIntegrity()`
returns valid. This is the headline gap, and it is also how an **accidental** loss hides: a power-loss WAL
truncation (or a torn write) can drop acknowledged appends, and the integrity check would not notice.

The chain being **unkeyed by default in the README/quickstart examples** (a separate audit finding) is the
companion problem: an unkeyed SHA-256 chain is only corruption-evident - a writer who can edit rows can also
re-chain them. That drift is fixed alongside this ADR by keying the examples (the recommended posture
ADR-0017 already names); it is not re-litigated here.

## Decision
> **Cross-process note (added 2026-06-16, see ADR-0032):** the "same critical section / transaction"
> guarantee below now rests on the **committed-head read under `BEGIN IMMEDIATE`** introduced by
> **ADR-0032 (cross-process-safe append)**, not on the in-process write gate alone. The in-process lock is
> sufficient only within one OS process; ADR-0032 supplies the cross-process foundation this section assumes,
> so the head anchor stays correct when several processes write one file. (Pointer only - this ADR is
> unchanged.)

Commit a single **head anchor** alongside the log and check it on a whole-log verification.

- **Storage.** Migration #8 adds a single-row table
  `chain_head (id INTEGER PRIMARY KEY CHECK (id = 1), head_sequence INTEGER NOT NULL, head_anchor BLOB
  NOT NULL)`. The `CHECK (id = 1)` pins it to exactly one row. Append-only migrations list - appended at the
  end, never reordered.
- **The anchor.** `head_anchor = ChainHash.ComputeHeadAnchor(key, head_sequence, head_chain_hash)`: a MAC
  over a small **frozen canonical encoding** of `(head_sequence, head's stored chain_hash)`, big-endian and
  length-prefixed, with a domain-separation tag (`"metatron:head\0"`) so a head anchor can never collide with
  a per-row chain hash even under the same key. `key` is the **same mode and key as the chain** - keyed
  (HMAC-SHA256) when a `chainKeyProvider` is configured, unkeyed (SHA-256) otherwise. Pure, deterministic,
  golden-tested (known-answer constants in `ChainHashTests`).
- **On every committed append** (both the plain and the expected-version paths), the store UPSERTs
  `chain_head` to `(1, newSequence, ComputeHeadAnchor(key, newSequence, newChainHash))` - **in the same
  critical section / transaction as the row insert and the in-memory `_lastChainHash` update**, so the head
  record can never lag the log. A rolled-back expected-version conflict leaves both the row and the anchor
  untouched.
- **`VerifyIntegrity()`**, after the existing chain walk, reads `chain_head`. On a **whole-log** walk (from
  the start, reaching the true head) it recomputes the expected anchor from the **actual** head (the max
  `sequence` and that row's stored `chain_hash`; genesis for an empty log) and FAILS - with a clear message
  ("Log head was truncated or altered: recorded head sequence N, found M …") - if `head_sequence` ≠ actual
  max sequence OR the anchor doesn't match (`CryptographicOperations.FixedTimeEquals`). A **ranged sub-walk**
  that does not reach the head skips the anchor check (it asserts only the range's internal consistency). The
  read-only `metatron verify` CLI performs the same check independently.
- **Maintenance consistency** (the part that, done wrong, manufactures false tamper-positives). Every
  sanctioned op that can move the head sequence or the head's chain hash re-commits the anchor in the same
  transaction as its mutation, via the shared re-chain routine:
  - `RewritePayload` re-chains the rewritten row forward → the head row's hash changes → re-anchor.
  - `RechainLog` recomputes the whole chain (e.g. adopting/rotating a key) → the head hash changes → re-anchor.
  - `TruncateBelow` removes a **prefix** then re-chains from genesis → the head **sequence** is unchanged but
    its hash changes → re-anchor; a **full** truncation empties the log → anchor records sequence 0 / genesis.
  - `ShredStreamKey` touches only the `stream_keys` table, never `events` → the head is unchanged → **no
    anchor work** (and `VerifyIntegrity` stays valid after a shred, as ADR-0018 requires).
- **Adoption.** Migration #8 creates the table empty. A non-empty log opened for the first time under this
  feature (or after a re-chain that predated the anchor) **seeds** the anchor from its actual head at
  construction, so it gains tail-protection from that open on. A database with **no anchor row** (created
  before the feature and not yet reopened, or constructed out-of-band) **skips** the anchor check - only
  stores carrying the row get tail-protection. This keeps legacy databases valid rather than failing them.

## What this detects, and the honest limits
- **Detects, even UNKEYED:** accidental tail loss (power-loss WAL truncation, torn write) and any third-party
  deletion of the newest rows - because the dropped tail makes actual-max < recorded `head_sequence`, and
  nothing updated `chain_head`. This alone closes the durability-vs-integrity gap (a lost acknowledged append
  no longer passes `VerifyIntegrity`).
- **Detects, additionally when KEYED:** a non-key-holder cannot forge a matching anchor for a shorter tail -
  so a third party who truncates AND tries to re-anchor is still caught.
- **Does NOT prevent a key-holder re-anchoring.** An attacker (or operator) holding the chain key can rewrite
  the tail, re-chain it, and re-compute a matching head anchor - exactly the inherent limit ADR-0017 already
  states for the chain itself. Stronger properties (external/third-party anchoring, signatures, append-only
  remote witnesses) remain consumer-layer and out of scope, as in ADR-0017. The anchor raises the floor (tail
  loss is no longer silent) without changing that ceiling.
- **Tail-protection covers only stores carrying the anchor row** (created/migrated/reopened under this
  feature). A pre-feature database verifies exactly as before until it is reopened and adopts an anchor.

## Consequences
- (+) Closes the headline integrity gap: a truncated tail - accidental or malicious - now fails
  `VerifyIntegrity()` and `metatron verify`, where before it read clean.
- (+) Makes the durability story honest end-to-end: a lost acknowledged append is now *detectable*, not just
  *unlikely* (pairs with ADR's explicit `synchronous` default).
- (+) Pure, frozen, golden-tested encoding (mirrors the chain's discipline); reproducible byte-for-byte
  across OS/arch for unencrypted runs.
- (−) One extra UPSERT per append. Measured against the WAL fsync it is in the noise (see the spec's
  MEASURED section); the head row is never read on the hot read path.
- (−) One new public method on `ChainHash` (`ComputeHeadAnchor`) and one new internal table; no change to the
  `EventEnvelope`, the NDJSON trace, the committed replay goldens, or the `VerifyIntegrity` signature.

**Versioning:** new table via a tracked, end-appended migration; one additive public API on `ChainHash`.
Pre-feature rows/databases are unaffected (they verify as before, then adopt an anchor on reopen). Minor
bump on landing (0.x).
