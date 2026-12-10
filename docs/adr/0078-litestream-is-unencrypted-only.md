# ADR-0078 - Metatron: Litestream external backup is for UNENCRYPTED databases only (corrects ADR-0020)

**Status:** Accepted
**Date:** 2026-06-23
**Amends:** ADR-0020 (backup - document, don't build). Corrects its "encryption is no obstacle" claim.
**Relates to:** ADR-0029 (built-in durable replication - the encrypted off-box-backup answer), ADR-0035
(fail-closed encryption at rest).

## Context
ADR-0020 chose to *document* Litestream as the off-box backup answer and claimed "encryption is no obstacle -
the file is encrypted at rest, so replicas are too." That claim was never run against real Litestream (the dev
box is Windows, where Litestream is unsupported; GitHub #15 tracked the gap). The first real run - on Linux/x64
and macOS/arm64 with Litestream **v0.5.12** (2026-06-23) - refutes it.

Litestream is an external tool that opens the SQLite database file via **plain SQLite** to track its WAL.
Metatron encrypts the database at rest page-level (SQLite3MultipleCiphers / ChaCha20-Poly1305, including the
header), so a plain-SQLite open of an encrypted Metatron database returns `SQLITE_NOTADB` ("file is not a
database"). Litestream therefore cannot read - and cannot replicate - an encrypted Metatron database.
*Unencrypted* Metatron databases replicate and restore correctly (verified end to end: append → replicate →
restore → `VerifyIntegrity` + replay-to-head, the keyed chain intact, on both OSes).

This is not a Litestream version regression; it is inherent to encrypting the file when the backup tool has no
cipher support. Metatron's OWN built-in durable replication (ADR-0029) is unaffected: it is Metatron code
holding the key, so it reads its own encrypted database and ships the encrypted `-wal` bytes - that is the
encrypted off-box backup path.

## Decision
- **Litestream is documented as an UNENCRYPTED-database backup option only.** `docs/backup-litestream.md` now
  leads with an explicit encryption-boundary callout, and the env-gated `LitestreamInteropTests` runs on an
  unencrypted database (the keyed chain stays on, to prove the chain survives replication byte-for-byte).
- **Encrypted off-box backup is the built-in durable replication (ADR-0029)**, not Litestream - stated as the
  end-user answer in the doc's boundary table.
- **ADR-0020 stands** as the "document, don't build" decision; only its "encryption is no obstacle" claim is
  corrected here. (ADRs are immutable; this is the superseding record, and ADR-0020 carries an "Amended by"
  pointer to it.)

**Versioning:** docs + tests only → no package change, no version bump.

## Consequences
- (+) The backup docs are now true and end-user-clear: encrypted → built-in (ADR-0029); unencrypted →
  Litestream or built-in.
- (+) The Litestream interop claim is now *verified* on real Litestream (v0.5.12, Linux + macOS), recorded with
  dates in the results table.
- (−) Litestream no longer covers Metatron's default (encrypted) mode - but ADR-0029 already does, so no
  capability is actually lost; the correction is to the documentation, not the product.
- (−) A latent test deadlock (the `litestream replicate` server's stdout/stderr were never drained, which
  v0.5.x's chattier logging exposed as a pipe-buffer block) was fixed alongside this; without the first real
  run it would have stayed hidden.
