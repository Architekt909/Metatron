# ADR-0018 - Metatron: crypto-shredding via per-stream data keys

**Status:** Accepted; its mint timing (the key committed before the append) is superseded by [ADR-0108](0108-a-store-refuses-to-write-under-a-foreign-chain-configuration.md)
**Date:** 2026-06-11
**Builds on:** ADR-0001 (keys never enter the log), ADR-0007 (`RewritePayload` - the existing
hard-redaction path; `IPayloadCodec` - the per-row transform seam this generalizes). Roadmap
Tier 3 #11.

## Context
The append-only paradox: the log never deletes, but the real world demands forgetting - GDPR's
right to erasure, and our own products' features (a consumer's erasure feature, its
redaction-by-rewrite of secrets). Today the only mechanisms are whole-DB encryption (all-or-nothing) and `RewritePayload`
(surgical but per-event, and it mutates history through the maintenance door). The industry answer
is **crypto-shredding**: encrypt each stream's payloads with a stream-specific data key (wrapped
by the master key, stored outside the log); to forget a stream, destroy its key - bytes remain,
meaning is gone, append-only stays intact and the ADR-0017 chain unbroken.

## Decision
- Introduce optional **per-stream payload encryption**: a data key per StreamId (or per
  consumer-chosen key-scope label), wrapped by a master key from `IKeyProvider`, applied as a
  payload-level transform on the existing per-row codec seam (codec id marks encrypted rows, same
  pattern as zstd; transform order - compress, then encrypt - already established by ADR-0007).
- **`ShredStreamKey(scope)`**: destroys the wrapped data key and emits a Diagnostics event
  (e.g. `StreamKeyShredded`) so forgetting is itself auditable. Subsequent reads of affected
  payloads return a defined "shredded" result (shape at spec time - fail closed, never garbage
  bytes); envelope metadata (kind, sequence, stream, timestamps) remains readable so the log's
  structure survives.
- Wrapped keys live in a dedicated table in the same encrypted DB (tracked migration), never in
  the log (permanent rule).
- Opt-in per consumer. Honest positioning, recorded here and in docs: EDPB 2025 guidance says
  encrypted personal data is still personal data - key destruction alone may not fully satisfy
  GDPR erasure. Crypto-shredding is **defense-in-depth**; `RewritePayload` remains the hard-delete
  companion. Metatron provides mechanism, never compliance claims.

**Versioning:** additive (new codec path + maintenance API + migration) → minor bump on landing.

## Consequences
- (+) Stream-grained forgetting without breaking append-only, replay determinism for unaffected
  streams, or the hash chain; a consumer's erasure feature gets a principled substrate.
- (+) Completes the security story for the agent-audit positioning (encrypt everything, forget
  selectively, prove integrity).
- (−) Replay over shredded streams is permanently degraded - projections must tolerate the
  shredded result; the replay oracle gains a shredded-stream golden case.
- (−) Key-table management adds real complexity to the adapter (wrap/unwrap on the hot read path -
  measurement-first); cache design decided at spec time.
- (−) Must never be sold as a GDPR compliance button; the docs carry the caveat verbatim.
