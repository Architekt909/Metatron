# ADR-0046 - Metatron: VerifyIntegrity reads a single pinned snapshot (refines ADR-0017/ADR-0025)

**Status:** Accepted
**Date:** 2026-06-17
**Refines:** ADR-0017 (tamper-evident hash chain) and ADR-0025 (committed head anchor). Does not change what
is checked or the report shape - it fixes the READ ISOLATION of the check so its verdict is correct under
concurrent appends. Release-hardening cross-model audit finding **M-38**.

## Context
`VerifyIntegrity(from, to)` walks the chain (ADR-0017) and, on a whole-log walk, additionally checks the
committed head anchor (ADR-0025). On a file-backed store, verification runs on a per-operation read
connection (WAL readers do not block the writer - ADR-0012), so a concurrent append can commit while the
walk is in progress.

The walk is **several SQL statements**: the predecessor-hash probe, the row scan (`ORDER BY sequence`), the
actual-head read (`MAX(sequence)` + that row's hash), and the head-anchor read (`chain_head`). Those ran on
a connection in **autocommit**, so in WAL mode each statement took its OWN read snapshot. When an append
committed between the row scan (which stopped at head N) and the head/anchor reads (which now saw N+1), the
recorded anchor (re-committed by the append for N+1) disagreed with the rows the walk had actually verified
(through N). The whole-log head-anchor check then reported a **false** truncation -
`"Log head was truncated or altered: recorded head sequence N+1, found N …"` - on a perfectly intact,
atomically-anchored log. The chain itself is always internally consistent at any commit boundary (every
append re-commits the anchor in the same transaction as the row), so this was purely a read-isolation defect,
not a real integrity failure.

## Decision
The entire `VerifyIntegrity` read sequence runs inside **one deferred read transaction**, so every statement
observes a **single pinned WAL snapshot**.

A new internal `ExecuteReadInSnapshot` helper opens `BeginTransaction(deferred: true)` on the read
connection, runs the work, and rolls back (the walk is read-only). DEFERRED takes the snapshot lazily on the
first SELECT - matching every other read path's isolation - and avoids a needless write lock. Microsoft.Data.Sqlite
requires every command issued while a local transaction is pending to carry that same transaction object, so
the helper hands the transaction to the work, which enlists each command and helper (`ReadStoredHash`,
`ReadActualHead`, `ReadHeadAnchorRow`) on it.

On the serialized-reads path (`:memory:` / Exclusive locking - ADR-0028), reads already serialize on the
gated writer connection, so no concurrent append can interleave; pinning a snapshot there is equally correct
and keeps the two paths behaviorally identical.

## Honest scope
- This makes the verdict **point-in-time consistent**: `VerifyIntegrity` reports the state of the log as of a
  single instant, never a torn mix of two. It does not (and need not) freeze appends - a concurrent append
  simply lands after the pinned snapshot and is verified by the next call.
- Detection is unchanged: a genuine out-of-band edit, a truncated tail, or a head rewrite still fails and is
  still localized to the first diverging sequence. The fix removes false positives only; it adds no false
  negatives.

## Executable proof
`tests/Metatron.Tests/VerifyIntegritySnapshotTests.cs`:
- `Verify_never_falsely_fails_on_an_intact_log_while_a_writer_appends_concurrently` - a keyed, head-anchored,
  pooled file store: one thread appends hundreds of events while the main thread hammers `VerifyIntegrity()`.
  Every verdict must be `IsValid == true` (the log is intact at every commit boundary). Pre-fix this failed
  within a few hundred appends with a spurious "head was truncated" report; post-fix every verdict is valid.
- `Pinned_snapshot_still_catches_a_genuine_tamper` - an out-of-band payload edit is still detected and
  localized to its exact sequence, proving the snapshot pin did not blunt detection.

The existing `SqliteIntegrityTests`, `ChainHashTests`, `FailLoudCorruptionTests`, `CrossProcessChainTests`,
`EncryptedVerifiableTests`, and `SqliteConcurrencyTests` stay green.

## Consequences
- (+) `VerifyIntegrity` returns the correct verdict under concurrent appends - no false truncation/divergence
  on an intact log.
- (+) No public API, no on-disk format, no semantic change - a tighter read isolation only. The public-API
  goldens are unchanged; the chain/oracle goldens are unchanged.
- (−) The walk now holds a read snapshot for its duration (it already read on one connection for the whole
  call); with `wal_autocheckpoint` off (the replication profile) a very long verify pins the WAL against
  truncation for that span, the same as any long-running reader - bounded by the verify, which is itself a
  diagnostic, not a hot path.

**Versioning:** internal-only change (no public surface). Ships in the next release-hardening patch bump.
