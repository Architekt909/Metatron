# ADR-0103 - Crypto-shredding a key-scope label within a stream

**Status:** Accepted · **Superseded in part by [ADR-0121](0121-a-stream-id-holds-no-nul-and-no-unpaired-surrogate.md)** (a stream id holds no NUL and no unpaired surrogate)
**Date:** 2026-11-09
**Builds on:** ADR-0018 (crypto-shredding by per-scope data keys, which names "a data key per StreamId (or per
consumer-chosen key-scope label)"), ADR-0036 and ADR-0069 (AAD binding of payload and wrapped key), ADR-0044 (shred and
cache are atomic), ADR-0061 (propagating erasure), ADR-0067 (the bounded key cache), ADR-0075 (the offline re-key),
ADR-0081 (key scopes are ASCII), ADR-0086 (the bounded rewrite), ADR-0101 (read-only open), ADR-0102 (raw file key).
Ships in Metatron 0.54.0.

## Context

Crypto-shredding has one unit today: the stream. A consumer that keeps several classes of record in one stream, some of
which must be erasable on their own, can only hide those records, because destroying the stream's key also forgets
everything else in it. ADR-0018 anticipated this ("or per consumer-chosen key-scope label"), but the label form was
never built: `stream_keys.scope` is the stream id, the AAD is the stream id, and the external KEK name is the stream id.

The unit we need is finer than a stream and coarser than an event: (stream, label). The events table, the chain, a
published `kind`, and replay-to-sequence must not change. A log written before this release must still read, including
through a read-only open (ADR-0101), which refuses any schema other than the one it knows.

## Decision

1. **A label is an optional property of an event, `EventData.KeyScope`.** Null means an ordinary event of the stream,
   behaving exactly as before. A label is 1 to 128 visible ASCII characters (`EventData.ValidateKeyScope`), the same rule
   for an append and a shred: no whitespace, no control character, no Unicode. ASCII is the ADR-0081 decision for the same
   reason: a label names a key, so it must be the same bytes on every platform, with no normalization to depend on. The
   core stays domain-free: a label is an opaque consumer string, and Metatron never interprets it.

2. **The label travels in the stored value, not in a new column.** A labelled event is stored under one of two new
   `payload_codec` markers, `256` (verbatim) and `257` (compressed), as `labelLength (1 byte) || label ASCII || AES-GCM blob`.
   Three consequences follow at once. The chain hashes the stored value, so the label is covered by the chain with no
   change to the chain frame. No migration is needed, so `user_version` stays 13, every existing log reads as before, and
   a read-only open of a pre-0.54 log keeps working; a release that must migrate on first write would make such an open
   fail with "older schema" until some writer upgraded the file. The markers sit above 255 on purpose: `IPayloadCodec.CodecId`
   is a byte and published as open from 6 upward, so a consumer's codec can never take them. An older release that meets one
   fails loud on an unknown codec, as it should.

3. **A label has its own data key, wrapped under the stream's data key.** The hierarchy is master → stream key → label key.
   Destroying a label's key tombstones one row and forgets exactly that pair. Destroying the stream's key forgets the stream
   *and every label of it* by construction, with no enumeration, no window in which a label survives a stream shred, and
   no separate revocation list; a stream KEK revocation reaches a pair's wrap in every copy. A new label on a shredded stream
   fails closed, because its parent key is gone. The in-process cache is the one place a label key is held independently, so a
   whole-stream shred also retires the stream's cached labels, under the same `_keyGate` hold as the tombstone (ADR-0044).
   A pair still gets its own external KEK under a revocable provider (ADR-0061), so a backup can be made unrecoverable
   for one pair. The first labelled event of a stream mints the stream's own key row first; a labelled pair therefore always
   has a parent row, and the re-key relies on it.

4. **The pair is the address everywhere, and it cannot collide.** A stream id is an arbitrary non-blank string, so no text
   encoding of a pair could be kept apart from every possible stream. The labelled key-table row therefore uses a **BLOB**
   `scope` key: SQLite's storage classes compare by class first, so a BLOB is never equal to a TEXT stream id. The bytes are
   `0xFF 0x01 || streamByteLength (4 bytes, big-endian) || stream UTF-8 || label ASCII`, and the same bytes are the AAD. 0xFF
   starts no UTF-8 text, so it is disjoint from every stream's AAD; the length prefix keeps ("a:b", "c") apart from
   ("a", "b:c"). The external KEK name is `metatron-label-kek:<streamLength>:<stream>:<label>`, disjoint from the
   `metatron-scope-kek:` form. `PayloadKeyScope` derives the row key, the cache key, the AAD and the KEK name, so the four
   cannot disagree. The cache keys on the pair.

5. **`ICompactionMaintenance.ShredKeyScope(streamId, keyScope)` and `RevokeKeyScope(streamId, keyScope)`.** They mirror
   `ShredStreamKey` and `RevokeScopeKey`, and share their code: the routing to external revocation (ADR-0061), the atomic
   tombstone and cache poison (ADR-0044), and the fail-loud refusal when a propagating erasure is not available. A shred of a
   pair that holds no events seals it, confined to that pair, and repeats safely, as `ShredStreamKey` does for a stream. A
   failed external revocation surfaces after the local shred is durable; repeating the call finishes it.

6. **A label needs payload encryption.** A store with no `payloadKeyProvider` refuses a labelled append before anything is
   written, with an error that says why a file key (`Password` or `RawKey`) is not enough. A label on a store with no data
   key would silently break the promise of erasure.

7. **The other paths keep the pair.** Both rewrite paths read the row's label and re-encrypt under the same pair, so a
   rewritten secret never moves under a key its shred would not reach; rewriting an already-shredded event remains the plaintext
   hard-delete companion. A store with no `payloadKeyProvider` refuses to rewrite a labelled event, because it has no key to
   seal the new content under. The offline re-key (ADR-0075) walks BLOB rows too: a stream row re-wraps under the new master as
   before, and a label row re-wraps only its KEK layer under its stream's key, whose value the re-key preserves. The `metatron`
   inspector shows `256` and `257` as the same encrypted placeholder as codecs `2` to `5`.

## Alternatives rejected

- **An `events.key_scope` column.** It needs a migration, which either changes the chain frame (breaking every old chain or
  versioning the frame for little gain) or leaves the label unauthenticated. It also bumps `user_version`, so every existing
  log would be refused by a read-only open until some writer migrated it.
- **A text-encoded composite scope.** A stream named exactly like the encoding collides, and a stream id can be anything. A
  stored marker of "this row is labelled" cannot help the key lookup, which must find the row from the pair alone.
- **A separate key table.** It works, but it adds a migration, a second table for every key walk, and more ways to disagree,
  for no gain over a BLOB key in the existing table.
- **Independent master-wrapped label keys with a shred cascade.** Destroying the stream's key would have to enumerate and
  tombstone every label atomically, and a concurrent mint of a new label in another process could escape the cascade. A
  backup would need one revocation per pair. The key hierarchy gives the same result by construction.
- **Treating a label shred as an event rewrite** (`RewritePayload` per event). It changes stored bytes, re-chains, and does
  not reach backups. It remains available as the hard-delete companion.

## Consequences

- (+) A consumer can erase one class of records and keep the rest of the stream, with the same guarantees as a stream shred:
  the chain verifies, replay-to-sequence stays exact, and the shred reports through the same marker.
- (+) No migration. Every existing log reads, verifies, and can be opened read-only, unchanged.
- (+) Whole-stream erasure is complete by construction: it covers every label.
- (−) `stream_keys.scope` now holds BLOB values as well as TEXT in a column declared TEXT. Anything that reads the column must
  treat the value as what `FromStoredKey` says. The re-key does; a future reader must too.
- (−) The label is plaintext in the stored value, as `stream_id` is plaintext in its column. A label must not carry a secret.
- (−) A pair adds one key row and, under a revocable provider, one external key per label. Costs nothing unless labels are used.
