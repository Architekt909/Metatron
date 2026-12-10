# ADR-0052 - Metatron: cheap incremental integrity verification (O(1) `VerifyHead` + per-row chain-hash accessor)

**Status:** Accepted
**Date:** 2026-06-17
**Builds on:** ADR-0017 (tamper-evident hash chain - the per-row chain hash), ADR-0025 (tamper-evident head
anchor - the O(1) head commitment this exposes), ADR-0018 (crypto-shredding - why the chain digests STORED
bytes, the fact that shapes this design), ADR-0032 (cross-process-safe committed-head read), ADR-0046
(single pinned WAL read snapshot for a multi-statement verification).
**Amends:** nothing - purely additive. `VerifyIntegrity` is unchanged in behavior; this ADR factors out a
check it already performs and documents an incremental contract it already supports.

## Context
ADR-0017's backward chain + ADR-0025's head anchor make `VerifyIntegrity()` a strong whole-log integrity
oracle - but it is **O(N)**: it walks every row. A consumer that re-checks integrity *frequently* - the
motivating case is a **live integrity watch that re-verifies on each refresh** - cannot afford an O(N) walk
per tick on a large log.

Two cheaper checks are already latent in the design but were not first-class, callable surfaces:

1. **The head-anchor check is O(1)** - read the committed head row and the `chain_head` anchor, recompute,
   compare (ADR-0025). It catches tail-truncation and head-regression without walking the chain. But it was
   reachable only as the *tail* of a whole-log `VerifyIntegrity()`, not on its own.
2. **`VerifyIntegrity(fromSequence, toSequence)` already does a ranged walk** - an **O(delta)** incremental
   forward check from a watermark, trusting the prefix below `fromSequence` and anchoring on that
   predecessor's stored hash. Its use as a *watermark-driven incremental* check was never documented as a
   supported consumer pattern.

A consumer wants, per tick: catch tail-truncation + head-regression **cheaply (O(1))**, and catch a frontier
content-rewrite in the unwalked delta **in O(delta)** - falling back to the full O(N) walk only as a periodic
backstop.

**The fact that shapes the design.** A natural instinct is to expose the per-row chain hash and let the
consumer *recompute* it from the rows it reads, verifying content client-side. **That cannot work here:** the
chain (ADR-0017) digests the **STORED payload bytes** - post-encryption, post-compression - *deliberately*,
so the chain stays verifiable even after crypto-shredding destroys the plaintext (ADR-0018). A consumer
reading **decrypted logical envelopes** does not hold the bytes that were hashed and cannot reproduce the
hash. The incremental **content** check must therefore stay inside the adapter, where the stored bytes and
the chain key live.

## Decision
Expose two read-only accessors on `SqliteEventStore` (the adapter that owns the chain), and document
`VerifyIntegrity`'s incremental contract. No change to `EventEnvelope`, the NDJSON trace, the replay
goldens, or the `VerifyIntegrity` signature.

- **`VerifyHead() : HeadVerification` - O(1), read-only.** Factors ADR-0025's head-anchor check out of
  `VerifyIntegrity` into a standalone call. Reads the committed head row and the `chain_head` anchor under
  **one pinned WAL read snapshot** (ADR-0046 / cross-model M-38 - so a concurrent append committing between
  the two reads cannot make an intact, freshly-extended head look truncated), recomputes the anchor from the
  **actual** head, and constant-time compares both sequence and MAC. Returns a `HeadVerification`
  (`Metatron.Security`): `IsIntact`, a precise `HeadIntegrityStatus` (`Intact`/`Empty`/`TailTruncated`/
  `AnchorMismatch`/`NoAnchor`), the head's `(HeadSequence, HeadChainHash)` - the **watermark** - and a
  failure message. Fail-closed: a non-empty log missing its anchor row is `NoAnchor`, never green.
- **`ChainHashAt(long sequence) : byte[]?` - O(1), read-only.** A point lookup of a row's stored chain hash
  (null when the row is absent or predates the chain). The **per-row chain hash, exposed** - a consumer's
  watermark currency and cheap head-change detector. Returns a defensive copy.
- **`VerifyIntegrity(fromSequence, toSequence)` - documented, unchanged.** `fromSequence > 1` is the
  **O(delta) incremental forward walk** from a watermark; a full walk (`fromSequence <= 1`) stays the
  whole-history backstop that also re-checks the prefix and the tail anchor.

**The consumer composition (per tick):** `VerifyHead()` (O(1) - tail-truncation + head-regression) **plus**
`VerifyIntegrity(watermark + 1)` (O(delta) - frontier content-rewrite), advancing the watermark after each
clean tick; a periodic full `VerifyIntegrity()` as the whole-history backstop.

**Why an adapter accessor, not a field on `EventEnvelope`.** The per-row chain hash is a **Sqlite-adapter
integrity artifact, not a logical-event property.** Putting it on the core `EventEnvelope` would (a) leak
storage into the storage-agnostic core read type, and (b) couple the replay-oracle NDJSON trace and the
in-memory testing double - which does not chain - to a Sqlite-only value (a `null`-vs-hash divergence in
oracle comparisons). A dedicated adapter accessor keeps the core read type pure and the oracle untouched, and
`VerifyHead` returns the head's hash directly for the common watermark case.

## What this enables, and the honest limits
- **Enables** an affordable per-tick integrity check: O(1) for the head + O(delta) for the frontier, instead
  of O(N) every time. The watermark to drive the incremental walk is returned by `VerifyHead`.
- **The honest boundary** (stated in the README and the `metatron verify` CLI help): the per-tick check
  catches **tail-truncation, head-regression, and a content rewrite of any row AT OR AFTER the watermark**.
  A retroactive edit to a row **below** the watermark is caught only by a full `VerifyIntegrity()` - the
  periodic backstop.
- **No new detection capability** versus ADR-0017/0025 - the *same* threats, surfaced through
  cheaper-to-call APIs. The key-holder-can-re-anchor ceiling (ADR-0017 §limits, ADR-0025) is unchanged.
- `VerifyHead`, `ChainHashAt`, and the incremental `VerifyIntegrity(fromSequence)` perform **no writes**
  (asserted in tests by a before/after logical-state snapshot).

## Consequences
- (+) A live integrity watch becomes affordable: per-tick O(1)+O(delta) instead of O(N).
- (+) No change to `EventEnvelope`, the NDJSON trace, the replay goldens, or the `VerifyIntegrity` signature;
  the core read type stays storage-agnostic.
- (+) `VerifyHead` is the *same* head-anchor logic `VerifyIntegrity` already ran, factored out - one source
  of truth, not a reimplementation.
- (−) Two new public methods on the `SqliteEventStore` adapter + one new public result type
  (`HeadVerification` + `HeadIntegrityStatus`) in `Metatron.Security`. Additive; the public-API golden is
  re-baselined.
- (−) The per-row chain hash is exposed via an adapter accessor, not inline on the core envelope - a consumer
  that wants the hash alongside each read envelope makes a second call (`ChainHashAt`), or uses `VerifyHead`
  for the head. Deliberate (see Decision); revisitable if a real consumer needs the inline form.

**Versioning:** additive public API (two adapter methods + one result type + an enum). Minor bump on landing
(0.x) - shipped in 0.27.0.
