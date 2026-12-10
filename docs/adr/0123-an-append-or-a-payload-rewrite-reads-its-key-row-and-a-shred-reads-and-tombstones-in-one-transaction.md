# ADR-0123: an append or a payload rewrite reads its key row, and a shred reads and tombstones in one transaction

**Status:** Accepted
**Date:** 2026-12-09
**Supersedes in part:** [ADR-0044](0044-shred-cache-invalidation-is-atomic.md): its shred sequence (the tombstone
`UPDATE` in "autocommit: durable on return"), its lock order ("Lock order stays `_writeGate → _keyGate`"), and its
multi-process scope for writes ("other processes pick it up on their next uncached fetch / reopen"). The atomic
tombstone and cache poison inside one store, and the posture for another store's reads, stand.

## Context

Two faults sat in the shred up to 0.55.7. Two `SqliteEventStore` objects open on one file, in one process or in two,
are normal use, and both faults need that.

1. **Another store kept appending to a stream that was shredded.** The write-path key fetch, `GetOrCreateDataKey`,
   returned a cached data key without reading the key row. After store A ran `ShredStreamKey(S)`, store B still held
   S's live key in its own cache, so B's next append to S committed an event encrypted under the destroyed key.
   `Append` acknowledged it, yet every store opened later read it as `{"metatron.shredded":true}`. The same held for an
   append of several events, for `AppendAsync`, for a label of S that B had cached, for a label A shredded with
   `ShredKeyScope`, and for a new label on S, which B minted and wrapped under its cached stream key. A
   `RewritePayload` on B re-encrypted the new payload under the destroyed key.
2. **A shred racing another store's first key mint could leave a key-encryption key unrevoked.**
   `TombstoneScopeAndPoison` read the scope's key row and wrote the tombstone as two autocommit statements. `_writeGate`
   kept this store's writers out, but another store on the file could commit the scope's first key between the two.
   Under a revocable provider that row has `wrap_codec` 3. The shred read no row, its upsert turned the new row into a
   tombstone, and because it had read no row, `ShredScope` revoked nothing. `ShredStreamKey` returned normally while the
   row's key-encryption key (KEK) stayed at the provider, so a copy of the file made between the mint and the shred
   stayed readable.

## Decision

1. **The key row decides every append and payload rewrite.** On a store with payload encryption, `GetOrCreateDataKey`
   reads the scope's `stream_keys` row on the writer connection, inside the caller's `BEGIN IMMEDIATE` transaction,
   before it uses a cached key. Every write that encrypts under a scope passes through it: `Append` and `AppendAsync`
   for one event, the overloads that take a list of events, `RewritePayload` and `RewritePayloads`. A tombstone row
   returns no key. An append then throws `InvalidOperationException` ("was crypto-shredded") and its transaction rolls
   back, so nothing is written; a list of events that holds one shredded scope is refused whole. A rewrite then stores
   the new payload unencrypted, the hard-delete companion the crypto-shredding spec describes. A labelled pair reads
   its own row and its stream's row, so a pair whose stream was shredded is refused, and a new label on a shredded
   stream mints no key. A row read that finds the tombstone also replaces a stale live key in that store's cache with
   the tombstone, zeroing it. An append that repeats the idempotency key of a committed event still returns that
   event: it returns before the key fetch, as on one store.
2. **A transaction reads a scope's row once, and again after an eviction.** `KeyRowVerdicts` records, for each scope a
   write transaction read, whether its row was a tombstone. It compares the transaction it is given with the one it
   remembers, by reference, and a different transaction empties it first. So a verdict never outlives its transaction,
   and no caller has to clear it on commit or rollback. Inside the transaction a verdict stays true: `BEGIN IMMEDIATE`
   holds SQLite's write lock, so no writer, in this process or another, changes a key row. When the cache has evicted
   a scope's key, the fetch reads the row again. A set whose capacity grew past 16 entries is replaced by a new, empty
   one at the next transaction instead of cleared, so one append over many scopes does not make every later
   transaction pay for its size.
3. **The cache saves only the unwrap.** When the row is live and the cache holds its key, `GetOrCreateDataKey` hands out
   the cached key without an unwrap, so a `wrap_codec` 3 row does not fetch its KEK on every transaction. A label
   first reads its stream's key row to check for a tombstone; it fetches the stream's key only when its own key is not
   cached. A live row's
   key never changes: a tombstone is permanent, and `ForgetCachedDataKeys` drops the key a rolled-back mint cached.
4. **A shred reads, tombstones and commits in one transaction.** `ShredStreamKey` and `ShredKeyScope` begin one SQLite
   transaction `IMMEDIATE`, read the scope's key row, upsert the NULL tombstone and commit, then poison the cache. They
   take `_writeGate`, then SQLite's write lock, then `_keyGate`, and hold `_keyGate` from the read through the poison.
   The wait for the write lock comes before `_keyGate`, so this store's readers are not held up while another store
   writes. A throw before the commit rolls the tombstone back and poisons nothing.
5. **The revoke follows the commit and uses what that transaction read.** `ShredScope` revokes the scope's KEK after
   the commit, outside both gates, when the shred's transaction read `wrap_codec` 3 and the provider can revoke.
   Another store's first mint either commits before the shred's read, so the shred reads `wrap_codec` 3 and revokes
   that KEK, or waits for the shred's commit, reads the tombstone and is refused. A revoke that fails throws the
   provider's exception after the tombstone is durable.
6. **`RevokeScopeKey` and `RevokeKeyScope` keep their own shape.** They read and upsert in autocommit under
   `_writeGate` and `_keyGate`, as before. When they read no row, they refuse and write nothing, so they never
   tombstone a row they did not read.

## Why

The key table is the one record every store on the file shares; a store's cache is private to it. A write that
trusts the cache acts on whatever another store has not told it. Reading the row inside the write transaction costs
one primary-key seek, and the write lock the transaction already holds keeps that row still until the commit.
Checking SQLite's `PRAGMA data_version` first, and reading the row only when another connection had committed, was
rejected: one baseline per connection leaves the other cached scopes stale once it moves, and the read it would save
is about 0.1% of an append.

A shred's revoke decision must rest on the row it tombstones. One transaction makes the row it reads the row it
tombstones. The revoke stays after the commit: revoking first would hold the write lock of every store on the file
across a call to a key management service, and `KeyScopeShredTests` pins the tombstone-then-revoke order.

## Accepted residual

The read path is unchanged. `GetDataKeyForRead` still serves a cached key, so another store already open on the file
can still read a shredded stream through a key it cached before the shred, as ADR-0044 accepted. A write of that
store that reads the tombstone replaces the cached key with it, and a reopen starts with an empty cache.

A crash between the committed tombstone and the external revoke leaves a tombstone over a KEK the provider still
holds. A repeat `ShredStreamKey` or `ShredKeyScope` reads `wrap_codec` 3 again, because the tombstone keeps it, and
revokes. `RevokeKey` is idempotent.

A whole-stream shred revokes the stream's own KEK, not the KEKs of its labels. ADR-0103 decided this: a label's key
is wrapped under its stream's data key, so "a stream KEK revocation reaches a pair's wrap in every copy". The labels'
own KEKs stay at the provider.

Each write transaction reads one key row per scope it writes under, two for a labelled event, and one more after each
eviction of that scope's cached key. Measured on the maintainer's machine, a key-row read by primary key took 1.20 µs,
about 0.1% of the 1084.0 µs encrypted append the crypto-shredding spec measures.

## Consequences

- (+) After one store shreds a stream or a label, every other store on the file that encrypts payloads refuses its
  next new append to it, and no event such an append acknowledged reads back as the shredded marker. A store opened
  with no payload key provider writes plaintext and reads no key row, and a retry of an idempotency key that already
  committed still returns that event.
- (+) ADR-0103's rule that a new label on a shredded stream fails closed now holds on every store on the file that
  encrypts payloads, not only on the store that shredded.
- (+) A shred never tombstones a key row it did not read. When the shredding store's provider can revoke, it revokes
  the KEK of a `wrap_codec` 3 row it tombstones, and a mint that waits for the shred is refused.
- (+) An append to a live scope whose key is cached still fetches no KEK.
- (-) Every encrypting write transaction pays the key-row reads above.
- (-) The shred now holds SQLite's write lock for its read too: one point read longer than before.
- (-) Two internal test seams, `AfterShredKeyReadForTests` and `AfterWriteKeyReadForTests`, cost one null check each in
  production.
- **Versioning:** no public signature changes and no stored-format change: a patch bump, all four packages in
  lockstep.
