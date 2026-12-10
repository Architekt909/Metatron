# ADR-0061 - Metatron: dual crypto-shred erasure modes (local + propagating)

**Status:** Accepted
**Date:** 2026-06-18
**Builds on:** ADR-0018 (crypto-shredding / per-stream data keys), ADR-0014 + ADR-0031 (`IKeyProvider` / `DelegateKeyProvider`), ADR-0037 (secure-delete erasure recipe). Round 2 finding **M-02 / M-30**.

## Context
Today a single master key wraps per-stream data keys stored **inside** the encrypted DB; shred destroys the in-DB wrapped key, but every copy (WAL, replica, archive, backup) kept its own wrapped key and stays decryptable. Crypto-shred propagates to all copies only if the key material lives somewhere the copies do not - the standard envelope-encryption (KMS) pattern, for which the `DelegateKeyProvider` seam (KMS/vault/HSM) already exists.

There is a genuine boundary: a backup that restores standalone on any machine must contain everything needed to decrypt it, so destroying a key elsewhere cannot reach it; conversely, a backup whose decryptability depends on an external key is not standalone. "Self-contained portable backups" and "key-destruction propagates to backups" are mutually exclusive by construction - a logical wall, not a missing feature.

## Decision
Support **both modes**, selected by the configured key provider (the provider choice *is* the selection - not an independent flag):
- **Local self-contained (default):** today's in-DB shred + the documented erasure recipe (ADR-0037). The accompanying **data-lifetime matrix** enumerates every copy location (live DB, WAL, checkpoints, replicas, archives, snapshots, process memory) and the operator's erasure step per location (hard-delete via `RewritePayload` before export, or destroy/rotate copies).
- **Propagating erasure (opt-in):** per-scope key-encryption-key held in a **revocable** `IKeyProvider` (KMS/vault, or OS keystore), double-wrapping the in-DB data key; `ShredScope` **revokes the external KEK**, rendering every copy cryptographically unrecoverable. Requires extending `IKeyProvider` with an optional revoke/destroy capability (OS keystores delete; KMS/vault disable/schedule-delete; `DelegateKeyProvider` gains a destroy delegate).

**Guardrails (load-bearing):**
- **Fail loud on mismatch.** A propagating-shred request against a non-revocable provider **throws** - never a silent downgrade to local-only shred (inherits the key-provider "fail closed, never silently weaker" rule).
- **Mechanism, not compliance.** Both modes are documented as cryptographic *mechanisms*, never compliance guarantees (ADR-0018's positioning held verbatim, even in the strong mode). API named for the mechanism (`RevokeScopeKey`), never the regulation. Public copy is gated on the capability being runtime-verified.

## Honest scope
- OS-keystore-backed revocation is not portable: a backup restored on a different machine will not decrypt - correct for erasure, a footgun for legitimate restore; documented.
- Side note for positioning: Metatron is **not** a compliance product. Rigorous data-protection support is recorded as an aspiration, not a claim - we lack the regulatory expertise to certify compliance, so we deliberately do not claim it; contributions from practitioners with that expertise are welcome.

## Consequences
- (+) Deployments that need right-to-erasure get true propagating erasure; local-first deployments keep self-contained backups with an honest, documented boundary.
- (+) Rides the existing provider seam; opt-in; no server forced on local-first users; NOTs list untouched.
- (−) Heaviest item in the set: touches the `IKeyProvider` contract (adds revoke) and adds a per-scope KEK layer over ADR-0018 storage.
- (=) ADR-0018's in-DB storage model is preserved (double-wrap, not relocation).

**Versioning:** additive (provider capability + KEK layer + docs) → minor bump on landing.
