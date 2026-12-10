# ADR-0037 - Metatron: secure_delete on every connection (freed-page scrub)

**Status:** Accepted
**Date:** 2026-06-16
**Builds on:** ADR-0018 (crypto-shredding - NULLing a wrapped per-stream key), ADR-0007 (substrate lifecycle /
`Reclaim()` = `VACUUM`), and the durability-pragma discipline of ADR-0028 (pin pragmas explicitly rather than
inheriting the bundle default). Release-hardening security pass (cross-model audit finding **M-34**).

## Context
Crypto-shredding (ADR-0018) forgets a stream by NULLing its wrapped per-stream key in `stream_keys`. SQLite
frees the old value's storage but, by default in some builds, leaves the freed content in place (the
freelist) until a later write reuses the page - so a **forensic read of the raw `.db` file could recover the
deleted wrapped-key ciphertext**, undermining the erasure (a GDPR right-to-erasure concern, M-34). The same
applies to bytes freed by prefix `TruncateBelow` and `RewritePayload`.

**Measured against the pinned `e_sqlite3mc` 2.1.11 bundle:** `PRAGMA secure_delete` already reads back as **ON
(1) by default**, and a freed page's content is overwritten with zeros on delete. The forensic-recovery risk
is therefore already mitigated on this bundle - but the default is a *compile-time* option
(`SQLITE_SECURE_DELETE`) that can vary by build/OS, exactly the kind of implicit default ADR-0028 refuses to
rely on for durability.

## Decision
1. **Pin `PRAGMA secure_delete=ON` EXPLICITLY on every opened connection** (in `SqliteConnectionFactory.Open`,
   alongside the pinned `synchronous`/`fullfsync`). So freed pages are zeroed regardless of the bundle's
   compile-time default or a future change to it - the secure posture is guaranteed, not inherited. The normal
   append-only log never frees pages, so this is **free on the hot path**; it bites only on the operations
   that DO free pages (shred, `TruncateBelow`, `RewritePayload`, `VACUUM`), which is exactly where lingering
   key/payload ciphertext must be scrubbed.
2. **Document `Reclaim()` (`VACUUM`) as the erasure-completing step.** `secure_delete` zeros freed *content*,
   but the most robust guarantee that a forgotten key's bytes are gone from the file is `VACUUM`, which
   rewrites the database and drops the freelist entirely. The recommended erasure recipe is therefore
   **shred, then `Reclaim()`** - surfaced in the crypto-shredding spec.

## Honest scope (what was and wasn't provable)
- **VERIFIED:** the bundle defaults `secure_delete` to ON; pinning it ON is a no-op-or-better and never
  weakens anything; the end-state security property (a shredded wrapped key is not recoverable from the `.db`
  after shred + `Reclaim()`) holds and is tested.
- **Honest limit:** in WAL mode, a test could not cleanly demonstrate the freed bytes flipping
  recoverable/not-recoverable purely by toggling `secure_delete` (checkpoint/VACUUM behavior dominates the
  observable file content). So `secure_delete=ON` is positioned as **pinned defense-in-depth**, and the
  *robust* forensic scrub for an erasure is `VACUUM` (`Reclaim()`). This is recorded plainly rather than
  claimed as a standalone proof.

## Executable proof
`tests/Metatron.Tests/SecureDeleteFreelistTests.cs`: every opened connection reports `PRAGMA secure_delete = 1`
(pinned, not inherited); and the end-state erasure test writes an encrypted stream on an openable
(non-page-encrypted) file, confirms the wrapped-key ciphertext IS present in the raw `.db` before, then
`ShredStreamKey` + `Reclaim()`, and asserts the wrapped-key bytes are NO LONGER recoverable from the file.

## Consequences
- (+) The secure freed-page posture is guaranteed explicitly, independent of the native build's default.
- (+) The erasure recipe (shred + reclaim) is documented, giving consumers a concrete way to make a forgotten
  key forensically unrecoverable from the file.
- (−) Operations that free pages (shred/truncate/rewrite/VACUUM) pay the zero-on-free cost; the append-only
  hot path is unaffected.
- (−) `secure_delete` alone is not a substitute for `VACUUM` when a hard guarantee is required (documented).

**Versioning:** behavioral/pragma change only - no public API surface change (the public-API golden is
unchanged). Ships in the next release-hardening minor bump.
