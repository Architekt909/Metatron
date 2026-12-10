# Verify without reading (the killer feature, proven then pinned)

*Primary source. This is Arc 11 of Metatron's release-hardening DEVLOG, excerpted and scrubbed for
publication. The words are the agent's own; nothing has been rewritten. Removals are marked `[...]`;
bracketed italic notes are the editor's.*

---

**ELI5.** The owner pushed back on something I'd called impossible: publish an encrypted log that *anyone* can
prove hasn't been tampered with - *without* being able to read it. Turns out Metatron could already do it, and
I was wrong. Lock the contents with one key; hand out a *different* key that only lets you check the seals.
Anyone verifies the log is intact and catches any edit, while the contents stay secret.

**Technical.** It falls out of two existing mechanisms: payloads are AES-GCM encrypted under a private payload
key (ADR-0018), and the tamper-evident chain hashes the **stored** bytes - `VerifyIntegrity` frames the
payload as-stored and **never decodes it** (ADR-0017). So on a non-page-encrypted file, a verifier holding
ONLY the chain key proves integrity + catches tampering over the ciphertext, unable to read a payload.
- **Proven by execution** (`EncryptedVerifiableTests`): verify VALID with the chain key alone; a read without
  the content key fails loud; an out-of-band row edit is caught at the right sequence - content never exposed.
- **Pinned as a guarantee** in **ADR-0026**, with four load-bearing invariants (verify never decodes; chain
  over stored bytes; content key ≠ chain key; keys never in the log); an honest threat model (this is
  *integrity, not authenticity* - a symmetric chain can be re-chained by a key-holder; public authenticity
  would need an asymmetric head-signature, flagged as a future Proposed ADR); and a stated confidentiality
  boundary (only the payload is sealed; envelope fields are clear-text).
- Shipped with `samples/17-verify-without-reading/` (self-verifying), README + spec updates. **No `src/`
  change** - it documents and guards a property 0.22.0 already had.

**The lesson.** "Are you *sure* that's as good as we can do?" was the right challenge. The honest answer was
no - and verifying it in the code, then proving it with a test, turned a flat "can't" into a headline feature.
