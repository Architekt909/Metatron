# ADR-0044 - Metatron: crypto-shred cache invalidation is atomic with the DB tombstone (refines ADR-0018)

**Status:** Accepted · **Superseded in part by [ADR-0123](0123-an-append-or-a-payload-rewrite-reads-its-key-row-and-a-shred-reads-and-tombstones-in-one-transaction.md)** (the shred reads, tombstones and commits in one transaction; the lock order is `_writeGate`, SQLite's write lock, `_keyGate`; another store's next write reads the key row)
**Date:** 2026-06-17
**Refines:** ADR-0018 (crypto-shredding). Does not change the shred SEMANTICS - it tightens the in-memory
data-key cache's invalidation ordering so a shred and a concurrent read are correctly serialized.
Release-hardening cross-model audit finding **M-32**.

## Context
Crypto-shredding (ADR-0018) forgets a stream by NULLing its wrapped per-stream data key in `stream_keys` and
poisoning an in-process unwrapped-key cache (`_dataKeys`, guarded by `_keyGate`; a `null` entry is a "shredded"
tombstone). Reads consult the cache so they unwrap once per scope, not per row.

M-32: the shred performed the DB tombstone (`ExecuteWrite`, under `_writeGate`) and the cache tombstone in
**two separate critical sections** - the cache was poisoned in its own `_keyGate` hold AFTER the `ExecuteWrite`
returned (i.e. after the row was committed). That left a window: a concurrent reader on the file-backed path
(its key fetch is guarded only by `_keyGate`, not `_writeGate`) could read the still-live `wrapped_key` from a
pre-shred WAL snapshot and cache it - or serve a previously-cached live key - in the gap between the committed
DB tombstone and the cache poisoning. The result was a stale LIVE key used to decrypt a stream that had already
been shredded: the data the consumer asked to forget could still be read for a moment.

## Decision
The DB tombstone and the cache tombstone are made **one atomic critical section** against every key reader.

`ShredScope` now poisons the cache **under `_keyGate`, held ACROSS the committing tombstone UPDATE**, all inside
the `_writeGate`-held `ExecuteWrite`:

```
ExecuteWrite (holds _writeGate):
    lock (_keyGate):
        UPDATE stream_keys SET wrapped_key = NULL   // autocommit: durable on return
        _dataKeys[scope] = null                     // poison cache in the SAME hold
```

Because every key fetch (`GetDataKeyForRead`, `GetOrCreateDataKey`) also takes `_keyGate` for that scope, a
fetch runs EITHER wholly before this section (the shred's row is not yet committed - it observes the live key,
which is correct: that read is linearizably ordered *before* the shred) OR wholly after (it observes the NULL
tombstone). It can no longer read a live `wrapped_key` and then cache it after the shred. Lock order stays
`_writeGate → _keyGate` - the same order the `:memory:`/Exclusive serialized-read path already uses - so there
is no deadlock.

## Honest scope
- This closes the **in-process** race between a shred and concurrent reads. A read that *already fetched* the
  key for an in-flight decrypt that began before the shred completes with the pre-shred key - that read is
  ordered before the shred and is correct; it is not a leak.
- **Multi-process is out of scope** (separate finding): another process's in-memory cache is not invalidated by
  this process's shred. ADR-0018's posture stands - a shred is authoritative in the DB, and other processes
  pick it up on their next uncached fetch / reopen. The erasure runbook covers cross-copy propagation.

## Executable proof
`tests/Metatron.Tests/ShreddingOracleTests.cs`:
- `A_shred_concurrent_with_reads_is_atomic_no_live_key_survives_in_the_cache` (`Stress`) - over many rounds,
  primes the doomed scope's live key into the cache, then spins several readers on its payload while shredding
  it. Every read must return the live secret (ordered before the shred) or the shredded marker (after) - and
  once any reader observes the marker, NO later read may serve the live payload, and no read may throw a
  crypto/garbage error. Pre-fix the readers caught the cache serving a stale LIVE payload after the shred was
  observed; post-fix never. The existing shredding-oracle determinism/chain/fail-closed tests stay green.

## Consequences
- (+) A shred and concurrent in-process reads are correctly ordered: no stale live key survives in the cache.
- (+) No public API, no on-disk format, no semantic change - purely a tighter lock discipline; the public-API
  goldens are unchanged and the shred oracle is unchanged.
- (−) The shred's DB UPDATE now runs while `_keyGate` is held, briefly serializing key fetches for the duration
  of one small UPDATE - negligible, and shred is a rare maintenance operation, not a hot path.

**Versioning:** internal-only change (no public surface). Ships in the next release-hardening patch bump.
