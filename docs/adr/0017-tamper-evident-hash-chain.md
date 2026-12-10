# ADR-0017 - Metatron: tamper-evident log (hash chain)

**Status:** Accepted · **Amended by ADR-0025** (in-DB head anchor closing the tail-truncation gap noted in · **Superseded in part by [ADR-0119](0119-a-keyed-store-vouches-only-for-what-its-chain-key-signed.md)** (a keyed store vouches only for what its chain key signed)
§Consequences "external anchoring … out of scope").
**Date:** 2026-06-11
**Builds on:** ADR-0001 (append-only; no update/delete), ADR-0007 (the maintenance door - the only
sanctioned mutations, each emitting a Diagnostics event). Roadmap Tier 3 #10. Launch differentiator.

## Context
Metatron's append-only rule is enforced by API discipline; nothing *proves* after the fact that a
log file wasn't altered out-of-band (a different tool, a hex editor, a malicious actor with the
key). For the emerging audience - AI-agent audit trails, compliance-minded buyers in finance and
healthcare facing AI regulation - provable integrity is the product: "a cryptographically
verifiable audit trail of everything your agent did" is a sentence no competitor in the .NET
event-sourcing space can say. The ingredients exist: an HMAC-SHA256 helper (`Hmac`), key handling
(`IKeyProvider`), and a strictly ordered log. This is the hash-chain idea that makes a blockchain
tamper-evident, with none of the distributed-consensus baggage.

## Decision
- Each appended event additionally stores a **chain hash**: HMAC over (previous event's chain hash
  + canonical encoding of this envelope), keyed via `IKeyProvider` (key never enters the log,
  per the permanent rule). Genesis anchors the chain. Exact canonical-encoding/byte-layout framing
  is specified at spec time and documented field-by-field (crypto-framing comment rule).
- **`VerifyIntegrity()`** (full or ranged) walks the chain and reports the first divergence -
  exposed on the store and through the ADR-0016 CLI (`metatron verify`).
- **Maintenance-door interplay** (the hard design problem, named now): `RewritePayload`,
  `TruncateBelow`, and `ArchiveSegment` legitimately alter stored bytes. Each re-anchors the chain
  *auditably* - the corresponding Diagnostics event (`PayloadRewritten`, `LogTruncated`,
  `SegmentArchived`) participates in the chain and records the re-anchor, so verification
  distinguishes "sanctioned, logged maintenance" from "silent tampering."
- Per-event hashing cost on the append path → measurement-first; expected to be cheap relative to
  the SQLite write, proven before landing. Opt-in vs. always-on is decided at spec time
  (RECOMMENDATION: on by default - a sometimes-verifiable log is a weak claim).

**Versioning:** new column via tracked migration; pre-existing rows predate the chain (anchored at
adoption). Minor bump on landing.

## Consequences
- (+) The open-source launch headline; turns the append-only *policy* into a verifiable *property*.
- (+) `metatron verify` gives auditors and tests a one-command integrity check.
- (−) Crypto framing must be exactly specified and golden-tested - a chain that can drift across
  refactors is worse than none (the replay oracle covers the canonical encoding).
- (−) Honest threat model in docs: HMAC-based chaining detects tampering by anyone *without* the
  chain key; an attacker holding the key can re-chain. Stronger properties (external anchoring,
  signatures) are out of scope and noted as consumer-layer options.
- (−) **Not an anti-cheat mechanism for client-held data.** In deployments where the chain key
  lives on the client device (e.g. a local game save), the local player holds the key and can
  re-chain an edited database - the chain provides no tamper protection against the data's own
  owner. The chain protects against *out-of-band* tampering (a third party or a server receiving
  the log who does not hold the key). Docs and samples frame the game-save use case accordingly:
  tamper-evidence serves server-side log audits, not local anti-cheat.
