# ADR-0026 - Metatron: verify integrity without read access (publicly-verifiable, content-confidential log)

**Status:** Accepted
**Date:** 2026-06-15
**Names a guarantee that** ADR-0017 (tamper-evident hash chain) and ADR-0018 (crypto-shredding / payload
encryption) jointly yield, and ADR-0025 (head anchor) extends to the tail. It adds **no new code** - it
documents an emergent, now-tested property of existing mechanisms and pins the invariants that keep it from
eroding.
**Builds on:** ADR-0017 (the chain is computed over the STORED bytes; `VerifyIntegrity` localizes the first
divergence), ADR-0018 (payloads are AES-GCM encrypted at the payload level under a private payload key),
ADR-0025 (the in-DB head anchor closes tail truncation, also keyed by the chain key), ADR-0001 (append-only;
the log is the source of truth), ADR-0014 (key providers; keys never enter the log).

## Context
Three mechanisms Metatron already ships, when combined, produce something more than their sum: a log whose
**integrity is publicly verifiable while its content stays confidential**.

- **Payload-level encryption (ADR-0018).** When a `payloadKeyProvider` is configured, every payload is
  AES-GCM encrypted under a per-stream data key before it is stored. This is INDEPENDENT of whole-file page
  encryption (`SqliteDatabaseOptions.Password`): the payload ciphertext is what lands in the `payload`
  column regardless of whether the file itself is page-encrypted.
- **The chain is over STORED bytes (ADR-0017).** `VerifyIntegrity()` frames each row from its **stored**
  columns and hashes that frame; `FrameFromRow` takes the payload AS STORED (BLOB → raw bytes, TEXT →
  UTF-8) and **never decodes or decrypts it**. So verification hashes the payload *ciphertext* - it needs
  only the chain key, never the payload key. The head-anchor check (ADR-0025) likewise reads only stored
  hashes under the chain key.
- **An openable file.** When the file is NOT whole-file page-encrypted (no `Password`) - or is opened with a
  *published* page key - anyone can open it, read the rows and chain hashes, and run `VerifyIntegrity()`,
  while remaining cryptographically unable to decrypt the payloads.

Put together: hand a verifier the (publishable) **chain key** and withhold the (private) **payload key**.
That verifier can prove the log has not been altered and pinpoint any tampering, without reading one
payload. We did not set out to build this; it fell out of keeping the chain over stored bytes and encrypting
payloads independently of the file. This ADR makes it a first-class, committed guarantee with named
invariants, rather than an accident that a future refactor could quietly break.

## Decision - the guarantee, stated precisely
> **Given payload-level encryption (a `payloadKeyProvider`), a chain computed over the stored bytes, and an
> openable file, a verifier holding ONLY the chain (verify) key - not the payload (content) key - can prove
> the log's integrity and detect any tampering or corruption, while being cryptographically unable to read a
> single payload.** Hand out the verify key; never the read key.

Concretely, with the content key withheld: `VerifyIntegrity()` returns valid for an untampered log; reading
an encrypted payload **fails loud** (a typed `InvalidOperationException` naming the missing
`payloadKeyProvider` - never plaintext, never garbage); and any out-of-band edit to a stored row is caught
and localized to its first diverging sequence.

### Invariants that keep this from eroding (each traces to an ADR)
These are load-bearing. Breaking any one silently revokes the guarantee, so each is pinned here and guarded
by the executable proof:

1. **`VerifyIntegrity` MUST NOT decode or decrypt payloads.** It frames every row AS STORED (`FrameFromRow`)
   and hashes that. The day verification decrypts a payload, it would require the content key and the
   guarantee is gone. (ADR-0017.)
2. **The chain MUST be computed over the STORED bytes**, not the logical/plaintext payload. Encryption,
   compression, and codec framing are all upstream of the stored bytes the chain digests. (ADR-0017; the
   compression-invisibility contract of ADR-0007 explicitly does NOT extend to the chain - the chain sees
   the stored, possibly-compressed, possibly-encrypted bytes.)
3. **The content (payload) key is DISTINCT from the chain (verify) key.** They are separate constructor
   parameters (`chainKeyProvider` vs `payloadKeyProvider`), minted under separate names (`metatron-chain`
   vs `metatron-payload-master`). One may be published while the other is withheld. (ADR-0014/0017/0018.)
4. **Keys never enter the log.** Neither key is stored in `events` or anywhere a verifier reads; the chain
   stores only the resulting MAC. (Permanent rule; ADR-0014.)

If a future change must touch any of these, it is a NEW decision (a superseding ADR), not an in-place edit -
and `EncryptedVerifiableTests` must be updated deliberately, in the open, as part of that decision.

## Confidentiality boundary - stated plainly
**Only the PAYLOAD is encrypted.** Every other frame field is stored **plaintext** and IS read by the
verifier as part of the chain frame: `kind`, `stream_id`, `occurred_at`, `metadata`, and the
correlation/causation ids (ADR-0011). A verifier with the chain key - and indeed anyone who can open the
file - sees all of them in the clear.

Therefore a consumer using this for confidential-but-verifiable logs **MUST keep every secret inside the
encrypted payload and keep those frame fields non-sensitive.** Do not encode a person's identity, a private
file path, a PII-bearing correlation id, or a sensitive `kind`/`metadata` value into the envelope expecting
it to be hidden - it is not. (This mirrors crypto-shredding's own boundary in ADR-0018: a shred forgets the
*payload*; the envelope stays readable by design so the log remains walkable and verifiable.)

## Threat model - what "publicly verifiable" does and does NOT mean
Be honest about the cryptographic primitive. The chain is **HMAC-SHA256 (keyed)** when a `chainKeyProvider`
is configured - the recommended posture - or **SHA-256 (unkeyed)** otherwise. Both are **symmetric**. So:

- **"Publicly verifiable" here means integrity + tamper/corruption-evidence**, verifiable without the
  content key. That is the real, tested guarantee.
- **It is NOT public authenticity.** Because the chain is symmetric, a holder of the published chain key
  (or *anyone at all*, if the chain is unkeyed) could re-chain a DIFFERENT log that also verifies. The chain
  ALONE therefore does **not** prove that this file is *the author's* log, unforgeable by a third party. A
  key-holder can rewrite history and re-chain it - exactly the inherent limit ADR-0017 (§Consequences) and
  ADR-0025 (§"the honest limits") already state for the chain and the head anchor.
- **Authenticity comes from EXTERNAL pinning, not from the chain.** Committing the artifact (or just its
  head hash/anchor) to an append-only external witness the author controls - a git commit, a transparency
  log, a timestamping service - is what makes "this is THE author's log" checkable. That is a consumer-layer
  choice today, deliberately out of Metatron's scope (ADR-0017/0025).
- **The gold-standard public-authenticity primitive is an ASYMMETRIC signature over the head anchor** (sign
  with a private key, publish the public key, anyone verifies, none forge). That is **NOT in Metatron
  today.** It is flagged as a candidate FUTURE (Proposed) ADR, tracked in `docs/roadmap.md`, and is **not**
  implemented here.

## Executable proof
`tests/Metatron.Tests/EncryptedVerifiableTests.cs` proves the guarantee BY EXECUTION, not by assertion in
prose: it writes payload-encrypted events on an openable (non-page-encrypted) file; opens a second store
with only the chain key (no payload key) and shows `VerifyIntegrity().IsValid` is true; shows a read throws
the loud "payload-encrypted … no payloadKeyProvider" error; and shows an out-of-band `UPDATE` of a row's
ciphertext is caught at the right sequence - all without the content key. `samples/17-verify-without-reading/`
demonstrates the same end to end with a clean exit code.

## Consequences
- (+) A documented, committed headline capability: **prove integrity and detect tampering without read
  access.** A real differentiator for AI-agent audit trails and compliance-minded buyers who must let a
  third party *audit* a log without *reading* its contents.
- (+) The invariants are now named and guarded, so the property cannot erode silently - a refactor that
  decrypts during verify, or collapses the two keys, breaks `EncryptedVerifiableTests` and fails the gate.
- (−) The confidentiality boundary is a sharp edge: a consumer who puts secrets in the envelope instead of
  the payload leaks them. Documented here, in the README, in the chain/encryption spec, and demonstrated in
  the sample - but it is a consumer responsibility Metatron cannot enforce.
- (−) "Publicly verifiable" invites over-reading as "publicly authentic." The threat model above states the
  gap explicitly and points at external pinning (today) and a future asymmetric-signature ADR (Proposed) as
  the path to true public authenticity.

**Versioning:** documentation + a sample + an executable proof only. **No `src/` change, no API change**, so
**no version bump** - the guarantee is a property of the already-shipped 0.22.0 mechanisms (ADR-0017/0018/0025).
