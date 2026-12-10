# ADR-0075 - Metatron: faithful, identity-preserving ledger re-key

**Status:** Accepted · **Superseded in part by [ADR-0117](0117-replication-reads-the-files-sqlite-names-and-a-re-key-replaces-the-file-a-link-leads-to.md)** (through a symbolic link, the partial, the lock and the swap sit beside the real target file) · **Refined by [ADR-0125](0125-a-re-key-refuses-its-own-working-files-by-identity-and-a-completed-target-matches-the-sources-kept-facts.md)** (the re-verify and the existing-target no-op compare one list of kept facts, stream versions included)
**Date:** 2026-06-21
**Builds on:** ADR-0017 (tamper-evident hash chain), ADR-0018/ADR-0061 (crypto-shredding / per-stream key wrap +
KEK double-wrap), ADR-0025 (head anchor), ADR-0029/ADR-0053 (durable replication + restore watermark), ADR-0063
(at-rest cipher pin), ADR-0074 (race-safe per-stream key mint).

## Context
A Metatron ledger is sealed under three INDEPENDENT key materials: the whole-DB at-rest password (e_sqlite3mc
page cipher, ChaCha20 pinned - ADR-0063), the crypto-shredding payload master that wraps each per-stream data key
in `stream_keys` (ADR-0018/0061), and the tamper-evident chain HMAC key (ADR-0017/0025). Until now the public
surface could re-key exactly ONE of them: `ICompactionMaintenance.RechainLog()` re-chains under a new chain key.
There was no faithful way to rotate the *source secret* of a ledger on suspected key leak - `SqliteDatabaseOptions.Password`
is immutable, there is no public `PRAGMA rekey`, and per-stream keys could only be ERASED (`ShredStreamKey`/
`RevokeScopeKey`), never re-wrapped. A consumer that re-derived its keys therefore ORPHANED its ledger.

[internal project] (Metatron's financial audit-ledger consumer) needs an operator re-key: on suspected leak, rotate the
ledger's secret in place and keep the audit history. That requires all three layers rotated AT ONCE, with event
identity preserved exactly - anything that changes an id, sequence, timestamp, correlation, or payload plaintext
is not a re-key of an audit log, it is a new log.

The enabling observation (verified against the live engine, and by an empirical spike): the three layers are
disjoint byte regions. Payloads in `events` are encrypted under the per-stream DATA key, never under the master -
the master only wraps the small `stream_keys` blob. So re-keying the master is a *re-wrap* of those blobs
(unwrap-old → wrap-new) that PRESERVES each data-key value, leaving every payload ciphertext byte (and thus its
chain hash) untouched. Only the chain-KEY change forces a chain recompute, which `RechainLog` already does. The
page cipher is a fourth, orthogonal layer that `PRAGMA rekey` re-encrypts without touching logical row bytes.

## Decision
Expose one atomic, fail-closed, **build-then-atomic-swap** primitive - `SqliteEventStore.RekeyAsync(SqliteRekeyRequest,
IClock, IIdGenerator, CancellationToken)` returning `SqliteRekeyResult` - mirroring the offline
`RestoreFromArchiveAsync` idiom. Given the CURRENT key material (to open + verify the source) and the NEW key
material, it produces a re-keyed ledger that opens under the new keys, passes full `VerifyIntegrity`, and replays
identically. The target path MAY equal the source path (in-place atomic swap) or differ (write a new file).

The pipeline:
1. **Verify the source first.** Open under the current keys; run full `VerifyIntegrity` (genesis→head). A tamper /
   broken chain / removed head anchor ABORTS with a typed `LedgerRekeyAbortedException(SourceIntegrityFailed)` and
   produces NO target. A full decode of every event under the current keys both proves readability and captures
   the identity baseline (a streamed digest, bounded memory).
2. **Copy without writing the source.** SQLite online-backup through the source's own writer connection into a
   sibling `.rekey.partial`, still under the OLD password - the source's logical content is never written.
3. **Re-key the password.** `PRAGMA rekey` re-encrypts the partial OLD→NEW, keeping the pinned ChaCha20 cipher,
   on a rollback-journal connection (the build-then-swap makes rekey's non-atomicity moot).
4. **Re-wrap `stream_keys`.** Each live wrapped data key is unwrapped under the old master (+ old scope KEK for a
   wrap_codec-3 row) and re-wrapped under the new master (+ new scope KEK), preserving the data-key value. NULL
   (shredded) rows are SKIPPED, so a crypto-shredded stream stays shredded. The live wrap/unwrap and the re-wrap
   share one static helper, so they can never drift.
5. **Re-chain under the new chain key** via `RechainLog`.
6. **Re-verify the target, fail-closed.** Full `VerifyIntegrity` PLUS a mandatory full DECODE of every event under
   the new keys (the integrity check hashes ciphertext, so only a decode proves the re-wrap), PLUS an
   identity/replay-equality check against the source and a `user_version` / head / `sqlite_sequence` fidelity check.
   Any failure discards the partial and leaves the source intact.
7. **Place atomically** (`File.Replace` in-place, or `File.Move` to a distinct path).

Fail-closed, idempotent, offline:
- Every vendor (e_sqlite3mc / SQLite) error is translated into an actionable typed message; a wrong current
  password is `LedgerRekeyAbortedException(SourceUnopenable)`, never a raw "file is not a database".
- In-place re-run where the source no longer opens under the current keys but opens, verifies and decodes under
  the NEW keys returns `Performed = false` (a clean idempotent no-op).
- A source configured with a `ReplicationSink` is refused (re-key rebuilds the file; a live pump would ship frames
  for a file being replaced). A re-keyed file is a NEW replication generation - re-snapshot replication afterwards.
- Re-key is single-flight (an exclusive `.rekey.lock` beside the target) and rotates an ALREADY-encrypted ledger:
  encrypting a currently-plaintext ledger is refused (the cipher pin can't be guaranteed on first encryption), and
  the current/new payload providers must be supplied together or not at all. Every vendor error - wrong password,
  unreadable source, a storage fault while rebuilding, a missing target directory - is translated to a typed,
  actionable abort; no raw e_sqlite3mc/SQLite error ever leaks.

Metatron persists NO key-version history: optional opaque `PriorKeyVersion`/`NewKeyVersion` labels are echoed in
the result for the consumer's own seal to record. No new migration; the schema is unchanged.

## Consequences
- (+) An operator can rotate a leaked ledger secret in place and keep the entire audit history, byte-for-byte on
  replay. [internal project] can build its admin-gated operator re-key over this primitive.
- (+) All three key layers rotate as one atomic, verified operation; the source is intact on any failure and a
  bad source can never be laundered into a clean-looking target.
- (+) Crypto-shredding survives a re-key; a re-keyed file restores and replicates normally under the new password.
- (−) Re-key is OFFLINE and O(events) for the chain re-walk + O(streams) for the key re-wrap over a one-time
  physical copy of the file; the ledger must be quiesced and non-replicating during it.
- (=) No schema change, no migration; no new key-management framework - exactly this primitive. The wrap/unwrap
  routing is now a shared static helper the live path also calls (no behavioral change to the live path).

**Versioning:** additive public API → minor bump.
