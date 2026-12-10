# Spec - Metatron crypto-shredding (per-stream and key-scope data keys)

> The *why* lives in [ADR-0018](../adr/0018-crypto-shredding-per-stream-keys.md) and, for labels, in
> [ADR-0103](../adr/0103-crypto-shred-a-key-scope-within-a-stream.md); this is the *what* and *how*. The
> codec seam comes from ADR-0007 ([metatron-substrate-lifecycle.md](./metatron-substrate-lifecycle.md)); how this
> interacts with the hash chain is in [metatron-hash-chain.md](./metatron-hash-chain.md).

## Model

Payload encryption per stream is opt-in. Pass a `payloadKeyProvider` to `SqliteEventStore`, and every new payload
is encrypted with AES-256-GCM under a **data key per scope** before it is stored. **The scope is the stream id.**
Each data key is wrapped (AES-GCM) under the provider's master key (`metatron-payload-master`) and kept in the
`stream_keys` table (migration #7) of the same encrypted database, never in the log.

**To forget a stream, destroy its key** with `Maintenance.ShredStreamKey(scope)`. The bytes remain but their meaning
is gone. The log stays append-only, and the ADR-0017 chain stays intact by construction, because the chain hashes
the stored ciphertext.

**A key-scope label narrows the unit (ADR-0103).** An event can carry `EventData.KeyScope`, and is then encrypted under a key
of the pair (stream, label) instead of the stream's own key. `Maintenance.ShredKeyScope(stream, label)` destroys that one pair.
The label's key is wrapped under the stream's key, so the hierarchy is master → stream key → label key, and `ShredStreamKey`
therefore forgets a stream's labels too. Events without a label behave exactly as before.

## Surface and semantics

| Piece | Contract |
| --- | --- |
| `SqliteEventStore(..., payloadKeyProvider)` | Turns encryption on for all new appends. Compression runs outside the write gate, encryption inside it and inside the append transaction. The first use of a scope mints its key, wraps it and stores it in that transaction, so a refused or rolled-back append stores no key row, and the store evicts the key from its cache before it releases the write gate. |
| Codec markers | Published forever. `2` = AES-GCM with no associated data (AAD) over the verbatim UTF-8 payload. `3` = AES-GCM with no AAD over the configured codec's compressed bytes. **`4` and `5` are the AAD-bound successors of `2` and `3`**: AES-GCM with the row's `stream_id` as additional authenticated data ([ADR-0036](../adr/0036-payload-aad-stream-binding.md)). The stored value is `nonce(12) ‖ ciphertext ‖ tag(16)` in every case. The AAD is authenticated into the tag but not stored, so the layout and size do not change. Each encryption uses a random nonce. The GCM tag turns any bit flip, or a blob moved in from another stream, into a loud `AuthenticationTagMismatchException`, never into garbage plaintext. **Every new encrypted append and every `RewritePayload` writes `4` or `5`.** `2` and `3` are read-only legacy framings (data written before ADR-0036, decrypted with no AAD), so no migration is needed and old data stays readable; the marker selects the framing on read. The wrapped data key has its own marker and AAD rule; see `wrap_codec` below. |
| `ICompactionMaintenance.ShredStreamKey(scope)` | Sets the scope's key row to a **NULL tombstone** ("deliberately destroyed" is not the same as "never existed") and poisons the in-memory key cache. It never touches the `events` table. The consumer appends `Diagnostics.StreamKeyShredded(scope)` so the forgetting is audited (and chained). **Routing ([ADR-0061](../adr/0061-crypto-shred-dual-erasure-modes.md)):** it always shreds locally, and also revokes the scope's external key-encryption key (KEK) when one is escrowed (a revocable provider). It gives the best erasure available and never throws because a capability is missing. A scope that fails `EventData.ValidateStreamId` is refused with an `ArgumentException` before anything changes. |
| `ICompactionMaintenance.RevokeScopeKey(scope)` | **Explicit propagating erasure (ADR-0061):** a local shred plus a revoke of the scope's external KEK, so the scope is unrecoverable in every copy (live database, WAL, replicas, backups). It **fails loud** with `RevocationNotSupportedException` (an `InvalidOperationException` carrying `Scope` and `Reason`) when the provider cannot revoke or the scope has no escrowed KEK, and then **shreds nothing**; it never silently downgrades to a local-only shred. It is named for the mechanism, never for a regulation. See [the dual modes](#dual-erasure-modes-and-the-data-lifetime-matrix-adr-0061) below. It refuses a scope that fails `EventData.ValidateStreamId` with an `ArgumentException`, before anything changes. |
| `stream_keys.wrap_codec` (migration #9) | Versions the wrapped-key framing ([ADR-0069](../adr/0069-aad-scope-binding-for-wrapped-keys.md), ADR-0061), the key-layer twin of `payload_codec`. `1` = master-wrap with an empty AAD (read-only legacy; the migration default for older rows). `2` = master-wrap bound to the scope as AAD, which closes the wrapped-key transplant gap the payload layer alone left open. `3` = an outer per-scope external KEK-wrap over the inner master-wrap, both bound to the scope; it marks the key as escrowed for propagating erasure. New rows write `2` under a provider that cannot revoke and `3` under one that can. The marker selects the unwrap framing; the code never tries one framing and falls back to another. Older databases (no marker) default to `1` and unwrap unchanged. |
| `EventData.KeyScope` and the key-scoped framing | **ADR-0103.** Optional. A label is 1 to 128 visible ASCII characters (`EventData.ValidateKeyScope`; `null` is unlabelled). A labelled event is stored under payload codec `256` (verbatim) or `257` (compressed), both above the `byte` range a custom codec can use, as `labelLength (1 byte) ‖ label ASCII ‖ nonce ‖ ciphertext ‖ tag`, so the chain's stored-bytes hash covers the label and no migration exists. A store with no `payloadKeyProvider` refuses a labelled append before writing anything: a label with no key to destroy would break the promise of erasure. |
| `ICompactionMaintenance.ShredKeyScope(streamId, keyScope)` | **ADR-0103.** Tombstones the pair's key row and poisons the cache, exactly as `ShredStreamKey` does for a stream, and also revokes the pair's own external KEK when one is escrowed. An unknown pair is sealed, confined to that pair; a repeat is safe. A failed revocation throws after the local shred is durable, and the retry finishes it. `RevokeKeyScope(streamId, keyScope)` is the fail-loud propagating form, refusing and shredding nothing when no KEK is available. Both refuse a `streamId` that is blank or fails `EventData.ValidateStreamId`, before anything changes. |
| `stream_keys.scope` for a label | **ADR-0103.** A stream's row keeps the TEXT stream id. A pair's row uses a BLOB key, `0xFF 0x01 ‖ streamByteLength (4, BE) ‖ stream UTF-8 ‖ label ASCII`, which SQLite never treats as equal to any TEXT value. The same bytes are the pair's AAD for both the payload and the wrapped key (0xFF starts no UTF-8 text, so they differ from every stream's AAD). The pair's external KEK is `metatron-label-kek:<streamLength>:<stream>:<label>`. A pair's row is wrapped under its stream's data key, with `wrap_codec` `2` or `3` as for a stream. |
| Shredded reads | The defined result is `ShreddedPayload.Json` (`{"metatron.shredded":true}`), one documented, searchable constant. The envelope metadata (sequence, stream, kind, time, causality) stays readable. Projections over a log with shredded streams must tolerate it (`ShreddedPayload.IsShredded`). Passing the marker to `IEventSerializer.DeserializePayload(kind, json)` returns `RawUnknownEvent(kind, marker)`. It never deserializes the marker into the event's type, so a type with a `required` member cannot throw a `JsonException`, and a tolerant type cannot become a zeroed, fake event. |
| Appends to a shredded scope | **Fail closed** (`InvalidOperationException`): a forgotten stream, or a destroyed key scope, must not quietly collect new secrets. Use a new stream id or key scope. A new label on a shredded stream is refused the same way, because its parent key is gone. |
| `RewritePayload` or `RewritePayloads` over an encrypted event, on a store with no `payloadKeyProvider` | Refused with an `InvalidOperationException`. A single rewrite changes nothing; a bounded rewrite rolls back the refused transaction and keeps the ones it already committed. With no data key the new content would be stored unencrypted, out of reach of a later shred. Reopen the store with its provider. Plaintext rows still rewrite, and encrypted rows that are not targets are re-chained as usual. |
| `RewritePayload` after a shred | Allowed, and stored **unencrypted**. This is the hard-delete companion the ADR describes: replace the orphaned ciphertext with an explicit plaintext redaction marker. |
| Failure behavior | Encrypted rows with no provider: a loud configuration error. A wrong master key: `CryptographicException` from the authenticated unwrap. An encrypted row with no key row: a loud corruption error. A ciphertext blob moved from another stream (codec `4`/`5`): `AuthenticationTagMismatchException` on the stream-id AAD check. Never silent, never garbage. |

## Key cache (the hot-read concern) - a bounded LRU ([ADR-0067](../adr/0067-bounded-data-key-cache.md))

Unwrapped data keys are cached in the process, under their own lock (`_keyGate`; a cached `null` means shredded), so
a read unwraps a scope's key **once**, not once per row.

- **Bounded.** The cache (`DataKeyCache`) is a least-recently-used cache with a capacity of
  `SqliteDatabaseOptions.DataKeyCacheCapacity` (default 1024). A store that touches millions of scopes stays
  memory-bounded instead of collecting keys until it runs out of memory. The default holds about 32 KB of key
  material: it bounds a very large store and still covers a large working set. It is configurable, and correctness
  never depends on it; a miss re-unwraps the key from its durable row.
- **Zeroed on the way out.** Eviction zeros the evicted key (`CryptographicOperations.ZeroMemory`), so a forgotten
  key does not linger in the heap (ADR-0038). Overwrite (a re-mint or a shred) and dispose (`ClearAndZero`) zero it
  too.
- **Clone on hand-out.** The cache's own array is the only copy it zeros, and it never leaves the cache: a fetch
  returns a **clone**. The store decrypts after it releases `_keyGate`, so without the clone a concurrent eviction
  could zero a key that a reader is still decrypting with.
- **Tombstones count** against the bound and can be evicted. That is safe: the NULL row in the database is the
  source of truth, so a re-read still returns the marker and still blocks appends.
- **The key row decides a write.** An append, a batch and a payload rewrite read the scope's key row inside their
  write transaction before they use a cached key, and read it again after the cache evicts that key. A labelled
  scope also reads its stream's row; when the label's key is cached, the stream's key is not fetched. An append is
  refused when either row is a tombstone, also when another store on the same file wrote it. The transaction holds
  SQLite's write lock, so a re-read finds the same row. The cache only saves the unwrap.

**Measured** on the maintainer's machine, one harness: an encrypted append took 1084.0 µs against 1123.6 µs plain in
the same run, which is parity, because the per-commit fsync hides AES-GCM. A full encrypted decrypt read of 10,500
rows took 25.8 ms (about 2.46 µs per event) with the bounded cache and its per-row 32-byte clone, against 29.3 ms
before the cache was bounded. The clone costs nothing measurable next to the per-row decrypt and the SQLite I/O.

**Shred and read are atomic ([ADR-0044](../adr/0044-shred-cache-invalidation-is-atomic.md)).** `ShredStreamKey` and
`ShredKeyScope` run one SQLite transaction, begun `IMMEDIATE`: they read the scope's key row, write the tombstone and
commit, then poison the cache. They take `_writeGate`, then SQLite's write lock, then `_keyGate`, and hold `_keyGate`
from the read through the poison. So the database tombstone and the cache tombstone land in one critical section. A
concurrent key fetch of the same store takes `_keyGate` for the same scope, so it sees either the live key (its read
ordered before the shred) or the NULL tombstone. It can never read a live `wrapped_key` from the database and then
cache it after the shred. Another store on the same file cannot commit a key row between the shred's read and its
tombstone, so the `wrap_codec` that decides the revoke is the one the tombstone covers. `RevokeScopeKey` and
`RevokeKeyScope` read and upsert in autocommit under `_writeGate` and `_keyGate`.

## Interplay notes

- **Hash chain (ADR-0017).** The chain hashes stored ciphertext, and a shred changes nothing in `events`, so
  `VerifyIntegrity` passes across a shred (tested). A rewrite re-anchors the chain as usual.
  - **Verify without reading ([ADR-0026](../adr/0026-verify-without-reading.md)).** The chain authenticates the
    stored ciphertext and `VerifyIntegrity` never decodes it. So payload encryption plus a file that can be opened
    gives a log anyone can verify but only the key holder can read. A verifier with only the **chain** key proves
    integrity and catches tampering, while a read without the **payload** key fails loud; the two keys are
    different. **Confidentiality boundary:** only the payload is encrypted. `kind`, `stream_id`, `occurred_at`,
    `metadata` and the correlation ids are stored as plaintext, and the verifier reads them, so keep secrets in the
    payload. The full guarantee:
    [metatron-hash-chain.md](./metatron-hash-chain.md#verify-without-reading-a-publicly-verifiable-content-confidential-log-adr-0026).
- **`ArchiveSegment` exports logical payloads.** For an encrypted store the archive file is plaintext NDJSON,
  compressed with zstd; shredded rows export as the marker. Protect archives like any decrypted data; the API docs
  say so too.
  - **Why plaintext.** The encryption keys live in the machine's OS keystore (DPAPI, Keychain, libsecret) and never
    leave that machine, but an archive exists to be moved off it. An archive encrypted under those keys would be
    unreadable as soon as it moved or the keys rotated. A standard tool the operator keys (age, gpg, an encrypted
    volume) gives portable confidentiality better, because the operator holds the key. So Metatron does not
    encrypt archives; a built-in option can be added if a real use case appears.
  - **The guard.** On a store encrypted at rest (a database `Password` or `RawKey`, payload encryption, or both)
    `ArchiveSegment` throws an `InvalidOperationException` unless the caller passes `allowPlaintextExport: true`, an
    explicit acknowledgement. Turning encrypted data into a readable file is
    never silent.
- **The CLI** cannot decrypt (the keys belong to the consumer). `inspect` and `export` show codecs `2`–`5` and the
  key-scoped `256` and `257` as the documented `{"metatron.encrypted":true}` placeholder. `verify` skips their decode check; the chain walk still
  authenticates their stored bytes.
- **The in-memory double** does not encrypt (nothing is at rest to protect). Shredding is a property of the SQLite
  adapter.

## Dual erasure modes and the data-lifetime matrix (ADR-0061)

A shred reaches a *copy* of the data only if the key that copy needs lives somewhere the copy does not. Metatron
supports **both** modes. **The configured key provider selects the mode**; there is no separate mode flag.

- **Local, self-contained (the default).** Per-stream data keys are wrapped by the master key inside the database
  (ADR-0018). `ShredStreamKey` destroys the wrapped key in the live database. Every *copy* (WAL, replica, backup, a
  snapshot taken before the shred) kept its own wrapped key and can still be decrypted, so the operator erases
  copies as the matrix below says. Backups stay self-contained and portable.
- **Propagating (opt-in).** When the payload key provider is a **revocable** `IRevocableKeyProvider` (a
  `DelegateKeyProvider` over a KMS or vault with a destroy delegate, or an OS-keystore provider), each new scope's
  data key is **wrapped twice**: the outer wrap is a per-scope external KEK (`metatron-scope-kek:{scope}`, or
  `metatron-label-kek:<streamLength>:<stream>:<label>` for a key-scoped pair, ADR-0103,
  `wrap_codec` = 3), and the inner wrap is the in-database master wrap. ADR-0018's at-rest layer stays; the key is
  wrapped twice, not moved. `RevokeScopeKey` revokes that external KEK, so **every copy becomes unrecoverable at
  once**: without the KEK the outer unwrap fails with `AuthenticationTagMismatchException` on any copy.
  `ShredStreamKey` *routes* to this when the scope is escrowed; `RevokeScopeKey` *requires* it and fails loud
  otherwise.
  A store opened with `SqliteDatabaseOptions.NeverMintKeys` (ADR-0100) fetches the KEK by lookup only: a missing or
  revoked KEK is a `StoreKeyMissingException` naming it, and a new scope under a revocable provider cannot be written,
  because its KEK would have to be minted.

**The boundary, stated plainly.** A backup that restores on its own, on any machine, must contain everything needed
to decrypt it, so destroying a key elsewhere cannot reach it. A backup that needs an external key to decrypt is not
self-contained. "Self-contained portable backups" and "key destruction reaches backups" exclude each other by
construction; pick the mode that fits the deployment. Revocation backed by an OS keystore is **not portable**: a
backup restored on another machine will not decrypt. That is correct for erasure but a trap for a legitimate restore;
a KMS or vault is the right backing for propagating erasure across machines. See
[metatron-key-providers.md](./metatron-key-providers.md).

**Data-lifetime matrix**: where a scope's data can live, and the operator's erasure step for each place.

| Location | Local self-contained mode | Propagating mode (revocable provider) |
| --- | --- | --- |
| **Live database** (`events` rows) | `ShredStreamKey` sets the wrapped key to NULL, so reads return the marker; then `Reclaim()` (`VACUUM`) scrubs the freed bytes from the file. `RewritePayload` is the hard-delete companion for the ciphertext bytes. | `RevokeScopeKey` (local shred plus KEK revoke); then `Reclaim()`. |
| **WAL** (the `-wal` file) | Until it is checkpointed into the database and scrubbed by `Reclaim()`, it holds the same wrapped-key and ciphertext bytes; the same shred and reclaim cover it. A normal return of `Reclaim()` leaves the `-wal` truncated; while another connection holds it, `Reclaim()` throws `StoreBusyException` and the `-wal` can still hold those bytes. | Revoking the external KEK makes the WAL's copy of the wrapped key undecryptable at once. |
| **Checkpointed pages** | Part of the database file after a WAL checkpoint; covered by shred plus `Reclaim()`. | Covered by the KEK revoke. |
| **Replicas** ([ADR-0029](../adr/0029-durable-physical-replication.md) durable replication) | Each replica kept its own wrapped key, so the operator must shred and reclaim **on each replica**. Replication ships physical WAL bytes, not shred commands. A staging file is a whole copy of the database under the same keys, so it still decrypts an erased scope: a restore killed before its cleanup can leave `<DataSource>.<8 characters>.<3 characters>.tmp` with its `-wal` and `-shm` beside the target, and a base upload to `FileSystemReplicationSink` cut off by a crash can leave `base.db.<8 characters>.<3 characters>.tmp` in a generation folder. The middle is the random name `Path.GetRandomFileName` makes (lowercase letters and digits). Delete such a file with its `-wal` and `-shm`, only while no restore of that target and no replication into that sink runs, and only when its name has exactly that form. | One KEK revoke makes the scope unrecoverable on **every** replica at once. This is the main reason to choose the propagating mode. |
| **Archives** (`ArchiveSegment`) | Plaintext NDJSON by design. An already-shredded scope exports only the marker. An archive made before the shred holds plaintext: the operator must delete it or re-key it (age, gpg, an encrypted volume). A staging file `ArchiveSegment` could not delete is a plaintext copy of an export. Its name has the form `<archive>.<8 characters>.<3 characters>.partial`, whose middle is the random name `Path.GetRandomFileName` makes (lowercase letters and digits). Delete such a file with the archive, only while no `ArchiveSegment` of that range runs, and only when its name has exactly that form: a file of any other form, such as an archive moved aside after a refusal, is not a staging file. | The same: archives hold decoded plaintext, so protect or delete them. The KEK does not reach a plaintext archive that was already exported. |
| **Snapshots** (`snapshots` table) | Opaque consumer state. If it embeds a scope's payload, the consumer must rebuild or rewrite it (Metatron stores it as given). | The same: snapshots are consumer state, outside the key envelope. |
| **Process memory** | Keys are zeroed on cache eviction, overwrite and dispose (ADR-0038, ADR-0067); `memory_security=1` and the native secure-free scrub transient plaintext (ADR-0063). | The same, plus the per-scope KEK bytes are cloned and zeroed straight after each wrap or unwrap (never cached). |

## Freed-page scrub and the erasure recipe ([ADR-0037](../adr/0037-secure-delete-freelist-scrub.md))

Every connection sets `PRAGMA secure_delete=ON` (in `SqliteConnectionFactory.Open`, beside `synchronous` and
`fullfsync`), so SQLite zeros freed pages instead of leaving them in the freelist for forensic recovery. It is set
explicitly, not inherited from the native build's default. The append-only log never frees pages, so this costs
nothing on the hot path; it matters only for the operations that do free pages (shred, `TruncateBelow`,
`RewritePayload`, `VACUUM`).

Two more layers scrub memory ([ADR-0063](../adr/0063-encryption-provider-migration-and-cipher-pin.md)). The
SQLite3MultipleCiphers native build (`SQLite3MC.PCLRaw.bundle` 2.3.3) scrubs its cipher data structures when it frees
them. Each connection also sets `PRAGMA memory_security=1`, which scrubs heap allocations before they are freed. Both
add to Metatron's own zeroing of managed keys on dispose (ADR-0038).

**Recommended erasure recipe.** After `ShredStreamKey(scope)`, call `Maintenance.Reclaim()` (a
`main.wal_checkpoint(TRUNCATE)`, `VACUUM`, then a second `main.wal_checkpoint(TRUNCATE)`). A normal return makes the forgotten
wrapped-key bytes unrecoverable from the database file and leaves the `-wal` empty: `secure_delete` zeros freed
content, and `VACUUM` rewrites the file without a freelist. When `Reclaim()` throws `StoreBusyException`, a checkpoint
reported the `-wal` busy: close the other connections and run `Reclaim()` again. ADR-0037 states the full
position, including what `secure_delete` alone does and does not prove.

## Positioning

The European Data Protection Board's 2025 guidance says encrypted personal data is still personal data, so key
destruction alone may not fully satisfy erasure under the GDPR. Crypto-shredding is **defense in depth**;
`RewritePayload` remains the hard-delete companion. Metatron provides mechanism, never compliance claims.

Both modes, local and propagating, are documented as cryptographic **mechanisms**, never as compliance guarantees,
and the API is named for the mechanism (`RevokeScopeKey`), never for a regulation. Metatron is **not** a compliance
product. Its maintainers lack the regulatory expertise to certify compliance, so it does not claim it. Contributions
from practitioners with that expertise are welcome.
