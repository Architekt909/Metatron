# ADR-0100 - A key lookup that never mints

**Status:** Accepted · **Superseded in part by [ADR-0129](0129-key-providers-read-collection-locks-live-and-refuse-key-file-links.md)** (a not-found through a key-file link is not absence; a libsecret miss is absence only when no listed collection reads as locked or cannot be read)
**Date:** 2026-11-09
**Builds on:** ADR-0014 (cross-platform key providers), ADR-0031 (`DelegateKeyProvider`), ADR-0050 (key-provider
robustness), ADR-0061 (per-scope key-encryption keys, revocation), ADR-0069 (scope-bound key wraps), ADR-0038 (the store
keeps its own copy of a key). Ships in Metatron 0.51.0.

## Context

A consumer's background sweep opens other projects' encrypted logs to read them. The only way to get a key was
`IKeyProvider.GetOrCreateKey(name, size)`, which creates the key on first use. So a reader that opens a log whose key is
missing on this machine (a copied log, another user, a wiped keystore) silently minted a fresh junk key under that log's
name. That breaks the determinism obligation for any later reader and leaves key material behind. The store did this at
the open (the chain key and the payload master key) and later, at the first read or write of a scope (the per-scope
key-encryption key, or KEK). On macOS and Linux, existence is visible only through the provider.

A mint in a junk key's name also reads as tampering: the store reports authentication failures instead of "this machine
does not hold this key".

## Decision

1. **A capability interface `IKeyLookup : IKeyProvider`, in the core**, beside `IRevocableKeyProvider`, with `bool
   CanLookUp` and `bool TryGetKey(string name, int sizeInBytes, out byte[]? key)`. It returns the stored key, or false
   with nothing created when the keystore reports that the key does not exist. A locked or unreachable keystore, denied
   access, a damaged key and a key of another size all throw (`CryptographicException` from the shipped providers), so
   "absent" is never confused with "could not ask". Buffer ownership is `GetOrCreateKey`'s rule: the returned array may
   be the provider's own.

2. **Every shipped provider implements it.** `DpapiKeyProvider`, `UnprotectedFileKeyProvider`, `MacKeychainKeyProvider`
   (`SecItemCopyMatching`; only `errSecItemNotFound` is absence) and `LibsecretKeyProvider`
   (`secret_password_lookupv_sync`; see below). `InMemoryKeyProvider` checks stored entries and does not derive them. The
   file providers try to read the exact path and treat only the operating system's file-not-found and folder-not-found
   as absence, never a `File.Exists` check, which answers false for a file it may not see. A folder-not-found proves
   absence only when the nearest ancestor that exists is a directory: an ancestor that is a regular file (a misconfigured
   key directory), a dangling link, an ancestor that cannot be examined, or a path with no existing ancestor at all (a
   volume not mounted) fails closed.

   **libsecret needs two questions.** A null result from `secret_password_lookupv_sync` does not prove absence:
   the lookup asks to unlock a locked item, and when the user dismisses that prompt gnome-keyring reports no error and
   libsecret returns null with no `GError` (traced in gnome-keyring `gkd-secret-unlock.c` and libsecret 0.21.7
   `secret-methods.c`). So `TryGetKey` follows a null with `secret_service_search_sync` and no flags, which unlocks nothing
   and returns locked items too. No match is absence; a match with no password throws `CryptographicException`.

   A machine without the native libraries fails closed too: `LibsecretKeyProvider` translates a missing `libsecret`,
   `glib` or `gobject` into a `CryptographicException` that names the library to install, on creation, lookup and revoke.

3. **Decorators report what they wrap.** `CachingKeyProvider` and `ScopedKeyProvider` implement the interface, and their
   `CanLookUp` reflects the inner provider. A warm cache does not count: it cannot report absence. The cache keeps one
   cache and one gate with `GetOrCreateKey` and `RevokeKey`, and caches only validated hits; a miss or a failed lookup
   caches nothing, so a key restored later is found on the next call. `ScopedKeyProvider` resolves the name with the same
   `KeyNameScope.Resolve` as creation. `DelegateKeyProvider` takes an optional third delegate
   `Func<string, int, byte[]?> lookup`, where null means absent; without it the capability is not offered, and it is
   never inferred from `resolve`, which may mint.

4. **A store open option, `SqliteDatabaseOptions.NeverMintKeys`.** Every key the open and every later read or write needs
   is fetched by lookup through one internal policy (`StoreKeyPolicy`), so the open and the lazy per-scope KEK paths
   (`UnwrapDataKeyWith`, `WrapDataKeyWith`) cannot disagree. A key that does not exist throws `StoreKeyMissingException`
   (a `CryptographicException`), naming the key, by name, and the store path, and nothing is created. A provider that
   cannot look up is refused at the open, before the file is opened, with an `InvalidOperationException`: never a fallback
   to minting, and never a failure held back until a later read reaches that key. A scope that needs no KEK (`wrap_codec` 1
   or 2, or a tombstone) asks for none. A new scope under a revocable provider cannot be written, because its KEK would
   have to be minted; that write fails with the same error.

5. **The database password: `SqliteDatabaseKey.GetExistingPassword(provider, keyName, databasePath)`.** The password is
   derived by the composition before the store exists, so a store flag cannot stop a mint made while deriving it. This
   method derives the same password from an existing key, with the established encoding (`Convert.ToHexString`, the one
   `EncryptedStoreBuilder.DatabaseOptions` uses), and reports an absent key by name and database path. A reader uses it
   like this:

   ```csharp
   var options = new SqliteDatabaseOptions
   {
       DataSource = path,
       Password = SqliteDatabaseKey.GetExistingPassword(provider, "my-at-rest-key", path),
       NeverMintKeys = true,
   };
   using var store = new SqliteEventStore(new SqliteConnectionFactory(options), clock, ids,
       chainKeyProvider: provider, payloadKeyProvider: provider);
   ```

   A consumer who derives its password some other way must call `IKeyLookup.TryGetKey` itself. The option cannot help
   there, and no flag can.

The offline re-key (ADR-0075) is unchanged: it mints the new keys it was asked for.

## Consequences

- **Additive, so 0.51.0.** New public types and members only; existing providers, constructors and the default open keep
  their behaviour. A consumer provider that implements only `IKeyProvider` still works everywhere the option is off.
- `TryGetKey` on a Delegate provider with no lookup, and on a decorator over a non-lookup provider, throws
  `InvalidOperationException`; callers that must not mint check `CanLookUp` first (the store does).
- The option covers keystore keys only. An append still mints a per-stream data key inside the database, wrapped; that is
  not key material a keystore holds, and it is the write path's whole purpose.
- The store still opens the database file before the keys are fetched, so a refused open leaves whatever a failed open
  leaves (the writer connection is released). Only the capability refusal comes before the file is opened.

### What is not verified here

- **macOS and Linux.** The macOS and Linux paths of the lookup cannot run on the Windows development PC. They share their
  native calls and error handling with `GetOrCreateKey` (`TryCopyExisting`, `TryLookup`). `KeyProviderContractTests` runs
  them on those systems at push.
- **Keychain and a locked keychain (GUESS, not run).** The key-providers spec records that with the keychain locked the
  mint path reached `SecItemAdd`, so `SecItemCopyMatching` had returned `errSecItemNotFound` for an absent item. Whether a
  locked keychain ever reports an item it holds as not found has not been observed on a real Mac.
- **libsecret and a dismissed unlock prompt: closed by design, not run.** The second question in Decision 2 is built from
  the libsecret documentation and source. Running a locked keyring and a dismissed prompt needs a real Linux desktop
  session, so it has not been observed end to end.
