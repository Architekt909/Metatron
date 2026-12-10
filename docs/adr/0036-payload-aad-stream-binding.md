# ADR-0036 - Metatron: bind payload ciphertext to its stream (AES-GCM AAD)

**Status:** Accepted
**Date:** 2026-06-16
**Builds on:** ADR-0018 (crypto-shredding / per-stream payload encryption) and ADR-0007 (the per-row
`payload_codec` marker, a published compatibility contract). Release-hardening security pass (cross-model
audit finding **M-62**, with `claude`'s MINOR variant **N-03**).

## Context
Payload encryption (ADR-0018) framed each blob as `nonce(12) ‖ ciphertext ‖ tag(16)` with AES-256-GCM but
passed **no Additional Authenticated Data (AAD)**. GCM authenticates the ciphertext, so a bit-flip fails
loudly - but with no AAD the tag binds the blob to *nothing about its position*. A valid ciphertext blob could
be **transplanted** to another row (and, where keys are shared, another stream) and would still decrypt to
valid-but-wrong plaintext. Only a full `VerifyIntegrity()` chain walk caught it; a plain read did not.

Per-stream data keys (scope = `stream_id`) already make a *cross-stream* transplant fail on the key alone in
the common case - but that is incidental, not a stated guarantee, and an attacker who can also swap the
wrapped-key rows defeats it. The fix makes the binding explicit and authenticated.

## Decision
1. **Bind `stream_id` as AAD on every payload encrypt/decrypt.** `PayloadCrypto.Encrypt`/`Decrypt` take an
   `associatedData` span; payload encryption passes the UTF-8 bytes of the row's `stream_id`. The AAD is mixed
   into the GCM tag but **not stored**, so the on-disk blob layout and size are unchanged. Decryption derives
   the AAD from the row's own `stream_id`, so a blob bound to stream A presented under stream B fails the tag
   with `AuthenticationTagMismatchException` - a transplant can no longer decrypt to valid-but-wrong plaintext.
2. **New codec markers 4/5 distinguish the AAD-bound framing from the legacy no-AAD framing.** The published
   `payload_codec` markers (ADR-0007 compatibility contract) gain `4` = AES-GCM (stream_id AAD) over the
   verbatim UTF-8 payload and `5` = AES-GCM (stream_id AAD) over the configured codec's compressed bytes - the
   AAD-bound successors of `2`/`3`. **Every new encrypted append (and `RewritePayload`) writes 4/5.** Markers
   `2`/`3` become **legacy-read-only**: pre-ADR-0036 data keeps them and still decrypts with **no** AAD, so the
   change needs no migration and no data rewrite - the marker itself selects the right framing on read.
3. **Key-wrapping is unchanged (empty AAD).** Wrapping a per-stream data key under the master key binds no
   position, so it passes empty AAD - byte-identical to the previous wrapped-key blobs, so existing
   `stream_keys` rows keep unwrapping.
4. **The sequence is NOT yet bound** - payload encryption runs before the row's sequence is assigned
   (`NextSequence` is inside `InsertEvent`). Binding `stream_id` closes the cross-stream transplant (the M-62
   headline); a same-stream positional swap is already caught by the ADR-0017 hash chain via
   `VerifyIntegrity()`. **Follow-up (AI-suggested enhancement):** also bind the predicted `NextSequence`
   (accurate under the write lock since the ADR-0032 chain-fork fix) once encryption is reordered to inside
   `InsertEvent` - would additionally defeat a same-stream positional swap on a plain read.

## Invariants / consequences kept by the tests
- **A blob bound to stream A cannot be read under stream B**, even when the data key is made to match (the AAD
  alone rejects it) - never valid-but-wrong plaintext.
- **Normal reads are unaffected**: a blob read back in its own stream decrypts to the exact original payload.
- **Legacy codec 2/3 data still decrypts** (no-AAD read path), so the change is backward-compatible with no
  migration.
- **On-disk blob layout is unchanged** (`nonce ‖ ciphertext ‖ tag`); the AAD is never stored.
- **The replay-oracle / cross-platform chain goldens are untouched** - they deliberately exclude encryption
  (AES-GCM's random nonce is non-deterministic), so the codec-marker change cannot move a committed golden.

## Executable proof
`tests/Metatron.Tests/PayloadAadBindingTests.cs`: the ATTACK neutralizes the per-stream key difference (copies
stream A's wrapped key into stream B's slot) and transplants A's blob into B, then asserts the read fails with
`AuthenticationTagMismatchException` - proving the **AAD alone** catches it (RED with the binding neutered,
GREEN with it); a blob read in its own stream still round-trips; a manufactured legacy codec-2 (no-AAD) row
still decrypts; and a `PayloadCrypto`-level test shows same-key/different-AAD and same-key/no-AAD both fail.
`ShreddingOracleTests` now asserts fresh encrypted writes carry the AAD-bound markers 4/5.

## Consequences
- (+) Encrypted payloads are bound to their stream: the transplant attack is closed on the read path, not only
  by a full integrity verify.
- (+) Backward-compatible and migration-free - the codec marker selects the framing; old data reads unchanged.
- (−) Two encryption framings now coexist (2/3 legacy no-AAD, 4/5 stream-AAD). The marker disambiguates them
  forever; both are documented as permanent compatibility contracts.
- (−) The sequence is not yet part of the AAD (follow-up above); same-stream positional swaps remain a
  chain-verify catch rather than a read-time catch.

**Versioning:** internal surface only (`PayloadCrypto` and the codec constants are internal) - the public API
golden is unchanged. The on-disk framing change is handled by the new codec markers (additive, legacy stays
readable), so it is backward-compatible. Ships in the next release-hardening minor bump.
