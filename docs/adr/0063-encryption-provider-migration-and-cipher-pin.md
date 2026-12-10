# ADR-0063 - Metatron: migrate to the maintained SQLite3MC bundle; pin ChaCha20

**Status:** Accepted
**Date:** 2026-06-18
**Builds on:** ADR-0001 (encrypted substrate), ADR-0035 (fail-closed encryption at rest). Round 2 findings **M-14 / M-15** (dependency) and **B1 / M-05** (cipher pin). Supersedes the earlier "accepted-risk provider strategy" framing.

## Context
The at-rest encryption rides on `SQLitePCLRaw.bundle_e_sqlite3mc 2.1.11`, which is **deprecated** on NuGet. The deprecation is a *distribution* decision, not a library problem: the underlying **SQLite3 Multiple Ciphers** (SQLite3MC, @utelle) is MIT-licensed and actively maintained; Eric Sink stopped shipping the free `bundle_e_sqlite3mc` at 2.1.11 when he moved free encryption builds behind a paid build service. A maintained, free, MIT first-party binding exists: **`SQLite3MC.PCLRaw.bundle`** (current, tracking current SQLite3MC/SQLite). The current DB cipher is ChaCha20-Poly1305 (audit B1), but it is engaged *implicitly* and pinned by no test (B1), and a non-`mc` bundle silently writes plaintext (M-05, guarded by ADR-0035).

## Decision
- **Swap** `SQLitePCLRaw.bundle_e_sqlite3mc 2.1.11` → `SQLite3MC.PCLRaw.bundle` (current). Free, MIT, maintained, on current SQLite.
- **Pin the cipher explicitly** in the connection string (do not rely on the bundle default) and add a test asserting `PRAGMA cipher == chacha20` and a non-plaintext file header. Verify an existing ChaCha20 DB still opens after the swap (cipher-compat); if the new bundle's default differs, the explicit pin preserves compatibility.
- Ensure exactly one SQLitePCLRaw bundle in the graph (`Microsoft.Data.Sqlite.Core`, not full `Microsoft.Data.Sqlite`).
- Record the landed SQLite version in the README / SECURITY.md disclosure; confirm the native secure-free fix (SQLite3MC issue #230) complements ADR-0038 (managed key zeroing) - both layers now scrub.

## Cipher posture (kept, not unified)
The two encryption layers use the right tool each and are **not** unified:
- **DB-file layer:** ChaCha20-Poly1305 (native; cross-platform native build, constant-time in software).
- **Payload layer:** AES-256-GCM (ADR-0018; fast on AES-NI, broadest .NET support, already audited/golden-pinned). Switching it to ChaCha20 buys no security and re-churns audited crypto - explicitly rejected. The two layers share no code or keys; "consistency" would be cosmetic.

## Consequences
- (+) Off a deprecated package onto a maintained, free, MIT one on current SQLite, with current security fixes.
- (+) The cipher becomes pinned and test-asserted; the swap cannot silently change it.
- (−) Cipher-compat must be verified on the swap (CC, live repo) before it is called done.
- (=) Ascon (constrained/128-bit) and AEGIS (unfinalized) considered and rejected; ChaCha20 at the DB layer stands.

**Versioning:** dependency swap + test/disclosure → minor bump on landing.
