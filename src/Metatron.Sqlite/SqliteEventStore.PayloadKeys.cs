using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

// The per-stream data keys behind payload encryption: minting, wrapping (ADR-0069, ADR-0061), the bounded cache
// (ADR-0067), and crypto-shredding and revocation (ADR-0018, ADR-0061), for a whole stream or a labelled subset of one
// (ADR-0103). Kept on the store, not in a type of its own, because the shred's lock order spans the write gate and the
// key gate, and Dispose zeroes this state.
public sealed partial class SqliteEventStore
{
    // The IKeyProvider name for the crypto-shredding master key that wraps per-scope data keys (ADR-0018).
    internal const string PayloadMasterKeyName = "metatron-payload-master";

    // stream_keys.wrap_codec markers — how a wrapped per-scope data key is framed (ADR-0069 scope-AAD +
    // ADR-0061 KEK double-wrap), the key-layer analogue of the payload_codec markers (the PayloadCodecMarker
    // constants). The on-read
    // unwrap framing is selected deterministically from this marker (UnwrapDataKey), never by trying one
    // framing and catching the tag-mismatch — crypto routing is deterministic, like DecodePayload.
    //   1 = master-wrap, empty AAD — the pre-ADR-0069 framing, and migration #9's DEFAULT for legacy rows
    //       (so existing databases keep unwrapping byte-for-byte). Legacy-read-only: never written anew.
    //   2 = master-wrap bound to the scope as AAD (ADR-0069) — written for a non-revocable payload provider.
    //   3 = an outer per-scope KEK-wrap over the inner master-wrap, both bound to the scope as AAD (ADR-0061)
    //       — written for a revocable provider; the marker 3 row is itself the escrow signal that revoking
    //       the external scope KEK will propagate erasure to every copy.
    private const long WrapLegacyMasterEmptyAad = 1;
    private const long WrapMasterScopeAad = 2;
    private const long WrapKekThenMasterScopeAad = 3;

    // The IKeyProvider name of a per-scope key-encryption key (ADR-0061): one external KEK per scope, fetched
    // from the (revocable) payload provider. Revoking it renders every copy of that scope's data unrecoverable.
    // The ':' separator cannot collide with the two fixed key names (metatron-chain / metatron-payload-master).
    private const string ScopeKekNamePrefix = "metatron-scope-kek:";

    // The logical key name is the same on every platform (a stable contract many tests + the in-memory KMS depend
    // on). Where the ':' is a problem — a keystore that maps the name to a filename — the provider sanitizes it
    // itself: DpapiKeyProvider maps an invalid-filename name to a safe file internally, so the propagating
    // crypto-shred works on Windows without changing the name every layer above sees.
    // Kept internal so the white-box re-key tests reference it rather than hardcoding the string.
    internal static string ScopeKekName(string scope) => ScopeKekNamePrefix + scope;

    // Crypto-shredding state (ADR-0018): the master key that wraps per-scope data keys (null = payload
    // encryption off), and a bounded LRU cache of unwrapped data keys so the hot read path doesn't unwrap
    // per row (ADR-0067). A cached value is the live key; a null value is a shredded tombstone. Guarded by
    // its own gate because reads (own connections, concurrent) and writes (under the write gate) both consult
    // it; the cache hands out clones so a concurrent eviction can never zero an array a reader is decrypting.
    private readonly byte[]? _payloadMasterKey;
    private readonly Lock _keyGate = new();
    private readonly DataKeyCache _dataKeys;

    // What the current write transaction read from the key table, scope by scope (KeyRowVerdicts). Guarded by _keyGate.
    private readonly KeyRowVerdicts _keyRowVerdicts = new();

    // Test-only seam: invoked inside TombstoneScopeAndPoison after the shred reads the scope's key row and before it
    // writes the tombstone, with SQLite's write lock and _keyGate held. A test probes the lock from another connection
    // there, proving no other store can commit a key row between the shred's read and its write. Null in production: one
    // null-check per shred. Mirrors AfterReChainReadForTests.
    internal Action? AfterShredKeyReadForTests { get; set; }

    // Test-only seam: invoked by GetOrCreateDataKey right after each key-row read it makes, with the scope it read, under
    // _keyGate and inside the caller's write transaction. A test counts the write path's row reads with it. Null in
    // production: one null-check per row read.
    internal Action<PayloadKeyScope>? AfterWriteKeyReadForTests { get; set; }

    // The configured payload key provider, retained for the lifetime of the store (ADR-0061) so per-scope
    // key-encryption keys can be minted/fetched on demand and revoked on propagating erasure — distinct from
    // _payloadMasterKey, which is a defensive clone of one key the provider minted. _revocableKeyProvider is
    // the same provider when it can revoke (IRevocableKeyProvider with CanRevoke), else null: its presence is
    // the emergent selector for propagating erasure (there is no independent mode flag — ADR-0061).
    private readonly IKeyProvider? _payloadKeyProvider;
    private readonly IRevocableKeyProvider? _revocableKeyProvider;

    // True when crypto-shredding payload encryption is configured (ADR-0018).
    internal bool PayloadEncryptionEnabled => _payloadMasterKey is not null;

    // True when the database file itself is encrypted at rest (a Password was configured), whether or not payload
    // encryption is also on. Read by the archive guard: either layer makes a decoded archive a new plaintext copy.
    internal bool FileEncryptedAtRest => _factory.EncryptionConfigured;

    // Evicts the cached data keys of scopes that a failed write transaction may have minted (ADR-0086).
    // GetOrCreateDataKey mints a missing scope key inside the caller's transaction and caches it at once. If that transaction then rolls back, the key
    // row is gone but the cache still holds the key: a later append would encrypt under a key that was never
    // persisted, and those payloads would be unreadable after a restart. Evicting makes the key table the authority
    // again. Evicting a scope whose key WAS persisted costs one re-read. Call under the write gate, before it is
    // released, so no append can reach the cache between the rollback and the eviction.
    internal void ForgetCachedDataKeys(IEnumerable<PayloadKeyScope> scopes)
    {
        lock (_keyGate)
        {
            foreach (var scope in scopes)
                _dataKeys.Remove(scope);
        }
    }

    // Write-path key fetch (under the write gate, inside the caller's write transaction): the scope's key row → the cache
    // or an unwrap → mint. The key row decides what this fetch returns: another store on the same file may have shredded
    // the scope after this store cached its key, so the fetch reads the row in each write transaction before it uses a
    // cached key (KeyRowVerdicts remembers what this transaction read), and reads it again when the cache has evicted that
    // key. A label also reads its stream's row. A re-read is safe: the transaction holds SQLite's write lock, so the row
    // cannot change in between. The cache only saves the unwrap.
    // Returns null for a shredded scope (tombstone row) or for a labelled pair whose stream was shredded (ADR-0103).
    // First use of a scope mints a fresh CSPRNG data key, wraps it (master-wrap bound to the scope as AAD — ADR-0069 —
    // and, when the provider can revoke, additionally under a per-scope external KEK — ADR-0061), and persists the wrapped
    // blob + its wrap_codec. A labelled pair's key is wrapped under its stream's data key instead of the master
    // (ADR-0103), so the stream's key is fetched first (and minted when this is the stream's first encrypted event).
    // The raw data key never touches the database (permanent rule: keys never enter the log). Returns a clone;
    // the cache owns the canonical array so a concurrent eviction can never zero a key a reader is decrypting.
    private byte[]? GetOrCreateDataKey(PayloadKeyScope scope, SqliteTransaction transaction)
    {
        lock (_keyGate)
        {
            // This transaction already read the row: a tombstone refuses at once, and a live row takes the cached key
            // while the cache still holds it.
            if (_keyRowVerdicts.TryGet(transaction, scope, out var shredded))
            {
                if (shredded)
                    return null;
                if (_dataKeys.TryGet(scope, out var cached) && cached is not null)
                    return cached;
            }

            var (exists, wrapped, wrapCodec) = ReadKeyRow(_writeConnection, transaction, scope);
            AfterWriteKeyReadForTests?.Invoke(scope);
            if (exists)
            {
                // A live row's key never changes: a tombstone is permanent, and ForgetCachedDataKeys drops the key a
                // rolled-back mint cached. So a live cached copy is the row's key, handed out without an unwrap, which
                // for a wrap_codec-3 row would fetch the scope's external key. A cached label still needs its stream's
                // verdict, and takes only that: the stream's row, never its key. Fetching the stream's key here would
                // unwrap it for nothing and, in a small cache, evict the label's key it is about to hand out.
                if (wrapped is not null && _dataKeys.TryGet(scope, out var live) && live is not null)
                {
                    if (!scope.IsLabelled || !IsTombstoneInWrite(scope.StreamScope, transaction))
                    {
                        _keyRowVerdicts.Record(transaction, scope, shredded: false);
                        return live;
                    }

                    // The stream was shredded, so the pair reads as shredded too (ADR-0103), as CacheAndHandOut decides.
                    CryptographicOperations.ZeroMemory(live); // the clone is not handed out
                    _dataKeys.Set(scope, null);
                    _keyRowVerdicts.Record(transaction, scope, shredded: true);
                    return null;
                }

                // Not cached: unwrap, and a label fetches its stream's key to unwrap under, which also decides the
                // stream's verdict.
                var stored = CacheAndHandOut(scope, wrapped, wrapCodec, parent => GetOrCreateDataKey(parent, transaction));
                _keyRowVerdicts.Record(transaction, scope, shredded: stored is null);
                return stored;
            }

            // A labelled pair needs its stream's key to wrap under: a null here means the stream was shredded, and a
            // forgotten stream accepts no new secrets, labelled or not.
            var parentKey = scope.IsLabelled ? GetOrCreateDataKey(scope.StreamScope, transaction) : null;
            if (scope.IsLabelled && parentKey is null)
                return null;

            var key = RandomNumberGenerator.GetBytes(PayloadCrypto.KeyLength);
            byte[] blob;
            long codec;
            try
            {
                (blob, codec) = WrapDataKeyWith(scope, key, parentKey ?? _payloadMasterKey!, _revocableKeyProvider, _keyPolicy);
            }
            finally
            {
                if (parentKey is not null)
                    CryptographicOperations.ZeroMemory(parentKey); // the handed-out clone of the stream key is done
            }

            int inserted;
            using (var insert = _writeConnection.CreateCommand())
            {
                insert.Transaction = transaction;
                // The insert runs in the caller's write transaction, so it commits or rolls back with that write.
                // `ON CONFLICT(scope) DO NOTHING` (ADR-0074): if a row for this scope is already there, the insert
                // writes zero rows and the read-back below converges on that key, instead of a raw "UNIQUE constraint
                // failed: stream_keys.scope" on the scope `PRIMARY KEY`. scope is the table's `PRIMARY KEY`, so
                // `ON CONFLICT(scope)` targets exactly it. The value is TEXT for a stream and a BLOB for a labelled pair (ADR-0103); SQLite
                // never equates the two storage classes, so a pair's row can never be a stream's row.
                insert.CommandText = "INSERT INTO stream_keys (scope, wrapped_key, wrap_codec) VALUES ($scope, $wrapped, $codec) ON CONFLICT(scope) DO NOTHING;";
                insert.Parameters.AddWithValue("$scope", scope.StoredKey);
                insert.Parameters.AddWithValue("$wrapped", blob);
                insert.Parameters.AddWithValue("$codec", codec);
                inserted = insert.ExecuteNonQuery();
            }

            if (inserted == 0)
            {
                // Lost the first-mint race: another writer committed this scope's key between our ReadKeyRow above
                // and this INSERT. Discard the unused key and converge on the winner's — both writers end on the
                // same persisted key, so payloads from either side encrypt and decrypt interchangeably. The row must
                // be readable now (the conflict proves it exists); a missing read-back is genuine out-of-band
                // corruption, surfaced as a typed error rather than a raw vendor exception (ADR-0074).
                CryptographicOperations.ZeroMemory(key); // the minted-but-unused key never lingers in memory
                var (won, winnerWrapped, winnerWrapCodec) = ReadKeyRow(_writeConnection, transaction, scope);
                AfterWriteKeyReadForTests?.Invoke(scope);
                if (!won)
                    throw new InvalidOperationException(
                        $"{scope.Describe()} key mint hit a UNIQUE conflict, but no key row was readable back: the key table was altered out-of-band.");
                var winner = CacheAndHandOut(scope, winnerWrapped, winnerWrapCodec, parent => GetOrCreateDataKey(parent, transaction)); // a null key = shredded tombstone
                _keyRowVerdicts.Record(transaction, scope, shredded: winner is null);
                return winner;
            }

            var minted = (byte[])key.Clone();
            _dataKeys.Set(scope, key); // cache takes ownership of the minted key
            _keyRowVerdicts.Record(transaction, scope, shredded: false);
            return minted;
        }
    }

    // Write-path verdict without the key (under _keyGate, inside the caller's write transaction): true when the scope's
    // key row is a tombstone. Takes this transaction's recorded verdict, or reads the row and records it. A missing row
    // is not a tombstone: a shred always leaves one (an upsert), and nothing deletes a key row.
    private bool IsTombstoneInWrite(PayloadKeyScope scope, SqliteTransaction transaction)
    {
        if (_keyRowVerdicts.TryGet(transaction, scope, out var shredded))
            return shredded;

        var (exists, wrapped, _) = ReadKeyRow(_writeConnection, transaction, scope);
        AfterWriteKeyReadForTests?.Invoke(scope);
        shredded = exists && wrapped is null;
        _keyRowVerdicts.Record(transaction, scope, shredded);
        return shredded;
    }

    // Read-path key fetch: cache → key table on the connection that read the encrypted row, in that read's transaction
    // (null in autocommit). A missing row under an encrypted codec is corruption (the key is created before the first
    // encrypted append), reported loudly. Returns a clone; the cache owns the canonical array (so an eviction can
    // never zero a key a reader is mid-decrypt).
    private byte[]? GetDataKeyForRead(PayloadKeyScope scope, SqliteConnection connection, SqliteTransaction? transaction)
    {
        lock (_keyGate)
        {
            if (_dataKeys.TryGet(scope, out var cached))
                return cached;

            var (exists, wrapped, wrapCodec) = ReadKeyRow(connection, transaction, scope);
            if (!exists)
                throw new InvalidOperationException(
                    $"{scope.Describe()} has encrypted payloads but no key row: the key table was altered out-of-band.");

            return CacheAndHandOut(scope, wrapped, wrapCodec, parent => GetDataKeyForRead(parent, connection, transaction));
        }
    }

    // Caches a scope's stored key and returns the caller's copy: unwraps it unless the row is a shredded tombstone
    // (a null wrapped key, cached as null), gives the cache the canonical array, and hands out a clone. The clone is
    // what keeps a concurrent eviction, which zeroes the cached array, from zeroing a key a reader is decrypting with
    // (DataKeyCache). A labelled pair unwraps under its stream's key, fetched through fetchParent (the caller's own read
    // or write path); when that stream was shredded the pair reads as shredded too (ADR-0103). Must be called under
    // _keyGate.
    private byte[]? CacheAndHandOut(PayloadKeyScope scope, byte[]? wrapped, long wrapCodec, Func<PayloadKeyScope, byte[]?> fetchParent)
    {
        byte[]? unwrapped = null;
        if (wrapped is not null)
        {
            var parentKey = scope.IsLabelled ? fetchParent(scope.StreamScope) : null;
            if (scope.IsLabelled && parentKey is null)
            {
                _dataKeys.Set(scope, null);
                return null;
            }

            try
            {
                unwrapped = UnwrapDataKeyWith(scope, wrapped, wrapCodec, parentKey ?? _payloadMasterKey!, _payloadKeyProvider, _keyPolicy);
            }
            finally
            {
                if (parentKey is not null)
                    CryptographicOperations.ZeroMemory(parentKey);
            }
        }

        var handout = unwrapped is null ? null : (byte[])unwrapped.Clone();
        _dataKeys.Set(scope, unwrapped); // cache takes ownership of the canonical array
        return handout;
    }

    private static (bool Exists, byte[]? Wrapped, long WrapCodec) ReadKeyRow(SqliteConnection connection, SqliteTransaction? transaction, PayloadKeyScope scope)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        // wrap_codec selects the unwrap framing (ADR-0069/ADR-0061); a pre-migration-#9 row reads back its
        // DEFAULT 1 (legacy empty-AAD master-wrap), so old databases unwrap unchanged. The bound key is TEXT for a
        // stream and a BLOB for a labelled pair (ADR-0103), and an equality seek never matches across storage classes.
        cmd.CommandText = "SELECT wrapped_key, wrap_codec FROM stream_keys WHERE scope = $scope;";
        cmd.Parameters.AddWithValue("$scope", scope.StoredKey);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return (false, null, 0);
        var wrapped = reader.IsDBNull(0) ? null : reader.GetFieldValue<byte[]>(0);
        return (true, wrapped, reader.GetInt64(1));
    }

    // Wraps a per-scope data key under an explicit wrapping key (+ optional revocable provider), returning the blob and
    // its wrap_codec marker. The wrapping key is the payload master for a stream, and the stream's own data key for a
    // labelled pair (ADR-0103). The data key is always wrapped with the scope bound as AAD (ADR-0069), so a
    // wrapped key cannot be transplanted into another scope's row and unwrap — the key-layer analogue of the
    // payload-layer binding (the AAD is the same bytes PayloadKeyScope.Aad binds for payloads). When a revocable
    // provider is given (ADR-0061), the wrapped blob is then double-wrapped under a per-scope external KEK
    // (also scope-AAD): the in-DB wrap (ADR-0018's at-rest layer) is preserved underneath, and revoking the
    // external KEK renders every copy of the data key unrecoverable. The KEK bytes are zeroed right after use.
    // Taking the key/provider as parameters is what lets the re-key path wrap under the NEW master while the
    // live path wraps under the store's own master, from the same code.
    private static (byte[] Blob, long WrapCodec) WrapDataKeyWith(
        PayloadKeyScope scope, byte[] dataKey, byte[] wrappingKey, IRevocableKeyProvider? revocable, StoreKeyPolicy keyPolicy)
    {
        var aad = scope.Aad;
        var masterWrapped = PayloadCrypto.Encrypt(wrappingKey, dataKey, aad);
        if (revocable is null)
            return (masterWrapped, WrapMasterScopeAad);

        // The policy hands back a clone (ADR-0038): we zero it after use, and a provider may hand back its OWN cached
        // array by reference (the in-memory/delegate providers do), so zeroing the raw return would wipe the provider's
        // canonical key. Under NeverMintKeys a missing KEK throws rather than being minted for a new scope (ADR-0100).
        var scopeKek = keyPolicy.Acquire(revocable, scope.KekName, PayloadCrypto.KeyLength);
        try
        {
            return (PayloadCrypto.Encrypt(scopeKek, masterWrapped, aad), WrapKekThenMasterScopeAad);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(scopeKek);
        }
    }

    // Unwraps a stored wrapped data key under an explicit wrapping key (+ optional provider for the scope KEK), routing
    // deterministically on the wrap_codec marker (never try-then-catch — crypto routing is deterministic, like
    // DecodePayload's codec routing). 1 = legacy master-wrap with empty AAD (pre-ADR-0069 rows / the migration #9
    // default); 2 = wrap bound to the scope as AAD (ADR-0069); 3 = an outer per-scope KEK-wrap over the inner
    // wrap, both bound to the scope (ADR-0061). The wrapping key is the master for a stream and the stream's data key for
    // a labelled pair (ADR-0103). For marker 3 the external KEK is fetched from the provider by
    // name and zeroed right after use; if that KEK has been revoked the outer Decrypt fails with the typed
    // AuthenticationTagMismatchException — the "every copy unrecoverable" signal. An unknown marker fails loud (a
    // newer writer, or out-of-band tampering).
    internal static byte[] UnwrapDataKeyWith(
        PayloadKeyScope scope, byte[] wrapped, long wrapCodec, byte[] wrappingKey, IKeyProvider? provider, StoreKeyPolicy keyPolicy)
    {
        switch (wrapCodec)
        {
            case WrapLegacyMasterEmptyAad:
                return PayloadCrypto.Decrypt(wrappingKey, wrapped, PayloadCrypto.NoAssociatedData);

            case WrapMasterScopeAad:
                return PayloadCrypto.Decrypt(wrappingKey, wrapped, scope.Aad);

            case WrapKekThenMasterScopeAad:
                {
                    if (provider is null)
                        throw new InvalidOperationException(
                            $"{scope.Describe()} is KEK-double-wrapped (wrap_codec 3) but no payload key provider was supplied to fetch the scope key-encryption key.");

                    var aad = scope.Aad;
                    // The policy hands back a clone (ADR-0038): we zero it after use and a provider may return its own
                    // cached array by reference — zeroing the raw return would wipe the provider's canonical key. Under
                    // NeverMintKeys a missing or revoked KEK throws rather than being minted (ADR-0100).
                    var scopeKek = keyPolicy.Acquire(provider, scope.KekName, PayloadCrypto.KeyLength);
                    try
                    {
                        var masterWrapped = PayloadCrypto.Decrypt(scopeKek, wrapped, aad);   // outer KEK layer (ADR-0061)
                        return PayloadCrypto.Decrypt(wrappingKey, masterWrapped, aad);       // inner layer (ADR-0018)
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(scopeKek);
                    }
                }

            default:
                throw new InvalidOperationException(
                    $"{scope.Describe()} has an unknown wrapped-key format marker (wrap_codec {wrapCodec}); "
                    + "refusing to unwrap. The key table was written by a newer Metatron or altered out-of-band.");
        }
    }

    // Re-wraps ONE per-scope data key from an old wrapping key to a new one for the offline re-key (ADR-0075):
    // unwrap the data key under the OLD key (+ old provider for a wrap_codec-3 scope KEK), then re-wrap that same
    // 32-byte value under the NEW key (+ new revocable provider). A stream row re-wraps from the old payload master to
    // the new; a labelled row (ADR-0103) names its stream's data key as both old and new, because the master change does
    // not change the stream's key value, and only a KEK layer may move. Preserving the data-key value is the whole
    // point — the payloads in `events` are encrypted under it, never under the master, so re-wrapping the small
    // stream_keys blob leaves every payload ciphertext byte (and thus its chain hash) untouched. The intermediate
    // data key is zeroed the moment it has been re-wrapped. The new wrap_codec may differ from the old (e.g. a
    // legacy codec-1 row, or a revocability change between old and new providers) — that is intended and harmless:
    // wrap_codec is not part of the tamper-evident chain.
    internal static (byte[] Blob, long WrapCodec) RewrapDataKey(
        PayloadKeyScope scope, byte[] wrapped, long oldWrapCodec,
        byte[] oldMaster, IKeyProvider? oldProvider,
        byte[] newMaster, IRevocableKeyProvider? newRevocable)
    {
        // The offline re-key mints the new master and any new scope KEK by design (ADR-0075), so it never runs under the
        // existing-only policy (ADR-0100).
        var dataKey = UnwrapDataKeyWith(scope, wrapped, oldWrapCodec, oldMaster, oldProvider, StoreKeyPolicy.MintOnFirstUse);
        try
        {
            return WrapDataKeyWith(scope, dataKey, newMaster, newRevocable, StoreKeyPolicy.MintOnFirstUse);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    // The local in-DB shred of ShredStreamKey and ShredKeyScope (ShredScope, ADR-0018): upsert the scope's row to a NULL
    // tombstone (deliberately destroyed ≠ never existed) and poison the cache. The events table is NOT touched, so the
    // log stays append-only and the ADR-0017 chain stays intact by construction. The shred NULLs only wrapped_key and
    // leaves wrap_codec intact, so this returns the scope's PRE-shred wrap_codec (the caller uses it to decide whether an
    // external KEK is escrowed and must also be revoked), or NoKeyRow when no key row existed (a never-encrypted scope,
    // sealed by the tombstone against future appends).
    //
    // The read, the tombstone and the commit are one SQLite transaction, begun IMMEDIATE so it holds SQLite's write lock
    // from the start. No writer, in this process or another, can commit between the read and the tombstone: a first mint
    // by another store on the same file either commits before the shred's read, which then returns that row's wrap_codec
    // to ShredScope, or waits for the shred's commit and then reads the tombstone.
    // This method takes _writeGate (ExecuteWrite), then the SQLite write lock, then _keyGate. The wait for the write lock
    // happens before _keyGate, so this store's readers are not held up while another store writes. RevokeScope keeps its
    // own read and upsert in autocommit under _keyGate.
    //
    // ADR-0044: the DB tombstone and the cache tombstone are made atomic against every key reader of this store. The
    // cache is poisoned under the _keyGate hold that spans the read, the tombstone and the commit, and only after the
    // commit returns, so a commit that throws poisons nothing. So:
    //  • a key fetch (GetDataKeyForRead / GetOrCreateDataKey) also takes _keyGate for the same scope, so it runs
    //    either wholly before this critical section (the shred's row isn't committed yet — it observes the live
    //    key, which is correct: that read is ordered before the shred) OR wholly after (it observes the NULL
    //    tombstone). It can never read a live wrapped_key from the DB and THEN cache it after the shred. Poisoning
    //    the cache in a separate _keyGate hold after the commit returned would open exactly that gap: a reader
    //    could cache a stale live key (or serve one already cached) in between.
    //  • the (in-memory/Exclusive) serialized-read path already runs key fetches under _writeGate, so this hold
    //    fully serializes them; the file-backed read path serializes on _keyGate for the cache, which is enough.
    private long TombstoneScopeAndPoison(PayloadKeyScope scope)
    {
        return ExecuteWrite(connection =>
        {
            // Disposing the transaction uncommitted rolls the tombstone back, so a throw before the commit writes
            // nothing.
            using var transaction = connection.BeginTransaction(deferred: false);
            lock (_keyGate)
            {
                var (exists, _, wrapCodec) = ReadKeyRow(connection, transaction, scope);
                AfterShredKeyReadForTests?.Invoke();
                WriteTombstone(connection, transaction, scope);
                transaction.Commit();

                // Set(scope, null) overwrites a cached live key (zeroing its bytes) or seals a never-cached scope.
                PoisonCachedKey(scope);
                return exists ? wrapCodec : NoKeyRow;
            }
        });
    }

    // Marks a scope's cached key shredded (zeroing a live one) under _keyGate. A whole-stream shred also retires the cached
    // keys of every label of the stream, since they are wrapped under the key just destroyed (ADR-0103); a labelled
    // shred leaves the stream and its other labels alone.
    private void PoisonCachedKey(PayloadKeyScope scope)
    {
        _dataKeys.Set(scope, null);
        if (!scope.IsLabelled)
            _dataKeys.RemoveLabelsOf(scope.StreamId);
    }

    // Writes the scope's shredded tombstone (ADR-0018): upserts its stream_keys row with a NULL wrapped_key, creating
    // the row for a never-encrypted scope so it is sealed against future appends too. wrap_codec is left as it was
    // (the caller may need the pre-shred marker; a NULL key ignores it). Runs in the transaction it is given, which the
    // caller commits; given none, it runs in autocommit and the tombstone is durable on return. The caller holds the
    // write gate and _keyGate (ADR-0044).
    private static void WriteTombstone(SqliteConnection connection, SqliteTransaction? transaction, PayloadKeyScope scope)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            """
            INSERT INTO stream_keys (scope, wrapped_key)
            VALUES ($scope, NULL)
            ON CONFLICT (scope) DO UPDATE SET wrapped_key = NULL;
            """;
        cmd.Parameters.AddWithValue("$scope", scope.StoredKey);
        cmd.ExecuteNonQuery();
    }

    // TombstoneScopeAndPoison's result when the scope had no key row. Compared against the wrap_codec markers,
    // which are all positive, so it can never be mistaken for one.
    private const long NoKeyRow = -1;

    // ShredStreamKey and ShredKeyScope (ADR-0018 + the ADR-0061 routing, ADR-0103): always do the local in-DB shred; then,
    // if this scope was escrowed under an external KEK (wrap_codec 3) and the provider can revoke, also revoke that KEK so
    // the erasure propagates to every copy (WAL/replica/backup). When the provider can't revoke or the scope
    // was never escrowed, this is a local-only shred — deliberately NOT an error (call the revoke method to
    // require propagation and fail loud when it's unavailable). A revoke that is attempted but fails (e.g. KMS
    // unreachable) propagates — the local shred is durable, but a half-done propagating erasure is never hidden.
    internal void ShredScope(PayloadKeyScope scope)
    {
        if (_payloadMasterKey is null)
            throw new InvalidOperationException($"{ShredName(scope)} requires payload encryption (a payloadKeyProvider) to be configured (ADR-0018).");

        var wrapCodec = TombstoneScopeAndPoison(scope);

        if (wrapCodec == WrapKekThenMasterScopeAad && _revocableKeyProvider is not null)
            _revocableKeyProvider.RevokeKey(scope.KekName);
    }

    // The public method names for a scope's shred and revoke, so an error names the call the consumer made.
    private static string ShredName(PayloadKeyScope scope) => scope.IsLabelled ? "ShredKeyScope" : "ShredStreamKey";
    private static string RevokeName(PayloadKeyScope scope) => scope.IsLabelled ? "RevokeKeyScope" : "RevokeScopeKey";

    // RevokeScopeKey and RevokeKeyScope (ADR-0061, ADR-0103): explicit propagating erasure — destroy the local in-DB key
    // AND revoke the external scope KEK so the scope's payloads are unrecoverable in every copy. Fails loud (never a
    // silent local-only downgrade) when the provider can't revoke or the scope has no escrowed KEK; the capability and
    // escrow checks throw without writing anything, so a refused request leaves the scope untouched (the caller
    // can fall back to the local shred deliberately).
    internal void RevokeScope(PayloadKeyScope scope)
    {
        if (_payloadMasterKey is null)
            throw new InvalidOperationException($"{RevokeName(scope)} requires payload encryption (a payloadKeyProvider) to be configured (ADR-0018/ADR-0061).");
        if (_revocableKeyProvider is null)
            throw new RevocationNotSupportedException(scope.ReportedName, RevocationUnavailableReason.ProviderNotRevocable,
                $"{RevokeName(scope)} cannot propagate erasure for {scope.DescribeMidSentence()}: the configured payload key provider is not " +
                "revocable (not an IRevocableKeyProvider with CanRevoke == true). Wire a revocable provider, such as a " +
                "DelegateKeyProvider with a destroy delegate over a KMS/vault or an OS-keystore provider (ADR-0061), or use " +
                $"{ShredName(scope)} for a local self-contained shred. Failing closed: never a silent local-only downgrade.");

        // Verify escrow and write the local tombstone atomically (ADR-0044). When the scope is NOT escrowed under an
        // external KEK, nothing is written and we fail loud below — a refused propagating erasure must never
        // leave a partial local shred behind.
        var escrowed = ExecuteWrite(connection =>
        {
            lock (_keyGate)
            {
                var (exists, _, wrapCodec) = ReadKeyRow(connection, transaction: null, scope);
                if (!exists || wrapCodec != WrapKekThenMasterScopeAad)
                    return false;

                WriteTombstone(connection, transaction: null, scope);
                PoisonCachedKey(scope); // poison under the same _keyGate hold as the commit (ADR-0044)
                return true;
            }
        });

        if (!escrowed)
            throw new RevocationNotSupportedException(scope.ReportedName, RevocationUnavailableReason.ScopeNotEscrowed,
                $"{RevokeName(scope)} cannot propagate erasure for {scope.DescribeMidSentence()}: it has no escrowed external key-encryption " +
                "key (it predates revocable configuration, or was minted under a non-revocable provider, so no external key " +
                $"exists to revoke). Use {ShredName(scope)} for a local self-contained shred. Failing closed: nothing was shredded, " +
                "and never a silent local-only downgrade.");

        // The local tombstone is durable; now destroy the external scope KEK so every copy of the data becomes
        // cryptographically unrecoverable. Done after the local shred (crash-safe: locally shredded first) and
        // outside the write gate (a slow KMS/vault call must not hold the writer lock). RevokeKey is idempotent
        // and the shred left wrap_codec == 3 intact, so a call retried after a transient failure re-revokes.
        _revocableKeyProvider.RevokeKey(scope.KekName);
    }
}
