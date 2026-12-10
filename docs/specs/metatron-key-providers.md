# Spec - Metatron key providers (cross-platform)

> The `IKeyProvider` implementations. The *why* lives in
> [ADR-0014](../adr/0014-cross-platform-key-providers.md); this is the *what* and *how*. The port itself comes from
> ADR-0001: keys never enter the log, and the first request for a name gets a fresh random key, the same key every
> time after.

## Providers

| Provider | Package | Platform | Backing store | Key at rest |
| --- | --- | --- | --- | --- |
| `DpapiKeyProvider` | `Metatron.Sqlite` | Windows | DPAPI-protected blob files, current-user scope | a protected blob, never the raw key |
| `MacKeychainKeyProvider` | `Metatron.Sqlite` | macOS | a Keychain generic-password item: service = constructor argument (default `"Metatron"`), account = key name | held by the Keychain |
| `LibsecretKeyProvider` | `Metatron.Sqlite` | Linux | the freedesktop Secret Service (libsecret), default collection; schema = constructor argument (default `org.metatron.keys`), attribute `name` = key name. Key bytes are stored as base64, because Secret Service passwords are NUL-terminated UTF-8. | held by the keyring |
| `UnprotectedFileKeyProvider` | `Metatron.Sqlite` | any | **raw key bytes in plain files. Insecure by design; the name is the warning.** Only for containers and CI with no OS keystore. On Unix the files are created with mode 0600, a courtesy, not protection. | none |
| `DelegateKeyProvider` ([ADR-0031](../adr/0031-delegate-key-provider.md)) | `Metatron.Sqlite` | any | a `Func<string, int, byte[]>` the caller supplies: Azure Key Vault, AWS Secrets Manager, an environment variable, a KMS, an HSM, or bytes loaded earlier | wherever the delegate gets it |
| `InMemoryKeyProvider` | `Metatron.Testing` | any | keys derived deterministically from the name | a test double only |

**Platform guards ([ADR-0050](../adr/0050-key-provider-cross-platform-robustness.md)).** Each OS-keystore provider
throws `PlatformNotSupportedException` **when it is constructed** off its platform: `DpapiKeyProvider` off Windows,
`MacKeychainKeyProvider` off macOS, `LibsecretKeyProvider` off Linux. None of them waits to fail deep inside the first
key request.

`LibsecretKeyProvider` loads its native libraries from an ordered list of names (`libsecret-1.so.0`, then `.so.1`,
then the unversioned `libsecret-1.so`, and the same set for `libglib-2.0`, `libgobject-2.0` and `libgio-2.0`), registered through a
`DllImportResolver`. So it still loads on a distribution with a newer library version, or one that ships only the
development symlink.

## Contract (all providers)

- **Mint once.** The first request for a name mints a fresh random key of the requested size (default 32 bytes);
  every later request for that name returns the same key, across instances too for the durable providers. Names are
  isolated. Raw key material never touches disk in the clear, except, by its name, in `UnprotectedFileKeyProvider`.
- **The store keeps its own copies ([ADR-0038](../adr/0038-zero-key-material-on-dispose.md)).** `SqliteEventStore`
  takes a `Clone()` of the provider's chain and payload keys and, on `Dispose`, zeros its copies (and the cached
  unwrapped per-stream data keys) with `CryptographicOperations.ZeroMemory`, so key bytes do not stay in the heap for
  the life of the process. It clones rather than shares the array so that disposing one store never wipes an array
  the provider owns and may hand to another store. A provider that returns its cached array by reference (such as
  `InMemoryKeyProvider`) keeps that array intact.
- **Fail closed.** A locked or unavailable keystore (a locked Keychain; no Secret Service on a headless machine; a Linux
  machine without the libsecret, GLib, GObject or GIO native library) throws `CryptographicException`. No provider ever falls
  back silently to weaker storage.
- **First-creation races converge.** DPAPI and the unprotected provider create the file only if it is new and read the
  winner's file when they lose the race. On Linux and macOS they open the key directory before they write and fsync it
  after the publish, on both outcomes; a directory they cannot open refuses the create with nothing written, and a
  failed fsync removes the file the call created before it throws (when that removal fails too, the error names the file
  and says it was not handed back). A caller that read that file before the removal, including a race loser that found
  it already there, keeps a key whose file is then gone, an accepted residual (ADR-0118). A key file that already exists
  is read without a sync. On Linux and macOS, a key folder they create, with any missing parents, is synced into its
  parent before the key is written: a parent they cannot open refuses the create with nothing created, and a failed sync
  removes the folders the call created before it throws (when a removal fails too, the error names the folder). The
  Keychain provider retries the lookup on `errSecDuplicateItem`. libsecret re-reads after it stores, and a store with
  matching attributes replaces the item, so it takes a cross-process lock around its first mint (ADR-0079, ADR-0118): an
  `flock` on a lock file in a folder under the home directory the user database records for the user id. A lock
  directory it cannot create, or a lock file it cannot open, refuses the mint with a `CryptographicException` naming the
  path; only a file system that refuses `flock` mints without the lock.
- **`DelegateKeyProvider` leaves minting to the caller** (ADR-0031). It stores nothing itself. It validates its inputs
  and the delegate's result (not null, and exactly the requested size, or an actionable
  `InvalidOperationException`), and lets the delegate's own exceptions propagate unwrapped (fail closed). The same
  key per name, and failing closed, are the **caller's** job, because only the caller's backing store (vault,
  environment, KMS) can guarantee them. `KeyProviderContractTests` runs it over a durable file-backed provider, so it
  meets the full contract there, including durability across instances.

## Reading a key without creating it: `IKeyLookup` ([ADR-0100](../adr/0100-a-key-lookup-that-never-mints.md))

`IKeyLookup : IKeyProvider` (in the core package) adds `bool CanLookUp { get; }` and
`bool TryGetKey(string name, int sizeInBytes, out byte[]? key)`. Every shipped provider implements it. `TryGetKey` returns
the stored key, or false when the keystore reports that the key does not exist, and creates nothing in either case: no
key, no key folder, no mint-lock file.

- **Absent is not unavailable.** A locked or unreachable keystore, denied or failed access, a damaged key and a key of
  another size throw (`CryptographicException` from the file and OS-keystore providers; a delegate's own exception
  propagates unwrapped, ADR-0031). The file providers read the exact path and treat only the operating system's
  file-not-found and folder-not-found as absence; a `File.Exists` check answers false for a file it may not see. Either
  not-found is absence only when the entry at the key path is not a link: through a link, the not-found is about the
  link's target, so it throws, naming the link and its target. A folder-not-found is absence only when the key folder
  itself is missing and the nearest ancestor that exists is a directory, so a key directory that is really a file, or a
  key folder that exists when the walk looks, fails closed. On
  Linux a null `secret_password_lookupv_sync` result is absence only when `secret_service_search_sync` (no flags: it
  unlocks nothing) finds no item, and two live reads of the service's collections, just before and just after that
  search, agree and find none locked or unreadable. Each read lists the collections and reads each one's `Locked`
  property with `org.freedesktop.DBus.Properties.Get`. A locked collection may hide its items from the search, so a
  miss beside one throws a `CryptographicException` that names each such collection. A collection that appears, goes,
  locks or unlocks between the two reads may have hidden an item from the search, so a miss then throws a
  `CryptographicException` that says "the Secret Service's collections changed during the call", names each change,
  and asks for a retry. An item in a collection the service does not list is not seen. A dismissed unlock prompt
  returns null too, and an item with no password throws. `GetOrCreateKey` makes the same check before it stores, so a
  collection that reads as locked, or cannot be read, stops a first mint too.
- **The file providers mint on absence.** `GetOrCreateKey` creates a missing key folder and mints a new key whenever no
  key file is found there, so a key folder whose volume is not mounted can receive a new key; an existing deployment
  should open with the lookup that refuses an absent key (`TryGetKey`, which `NeverMintKeys` uses).
- **Same names and same buffers as creation.** A lookup resolves a name exactly as `GetOrCreateKey` does (the
  `metatron-scope-kek:<scope>` file mapping, and for a key-scoped pair `metatron-label-kek:<streamLength>:<stream>:<label>`, the Keychain service, the libsecret schema), and the returned array may be the
  provider's own, so a caller that zeroes key bytes copies them first.
- **Decorators report what they wrap.** `ScopedKeyProvider.CanLookUp` and `CachingKeyProvider.CanLookUp` reflect the inner
  provider, and a warm cache does not change that. The cache shares its one store and gate with `GetOrCreateKey` and
  `RevokeKey`, and caches only validated hits, so a key restored after a miss is found on the next call.
- **`DelegateKeyProvider`** offers lookup only when built with the `(resolve, destroy, lookup)` constructor; `lookup` returns
  the stored bytes, or null when the key is absent. Without it `CanLookUp` is false.

**`SqliteDatabaseOptions.NeverMintKeys`** (implied by `SqliteDatabaseOptions.ReadOnly`, ADR-0101) makes a `SqliteEventStore`
fetch every key it needs through this capability, at the open and at each later read or write of a scope's KEK. A key that does not exist throws `StoreKeyMissingException` (a
`CryptographicException`, with `KeyName` and `StorePath`), with nothing created. A provider that cannot look up (not an
`IKeyLookup`, or `CanLookUp` is false) is refused at the open with an `InvalidOperationException`, and never falls back to
minting.

**The database password** is derived by the composition before the store exists, so the option cannot stop a mint made while
deriving it. `SqliteDatabaseKey.GetExistingPassword(provider, keyName, databasePath)` derives it from an existing key with
the established encoding (`Convert.ToHexString`), and reports an absent key by name and database path (ADR-0100).

**A raw file key** ([ADR-0102](../adr/0102-a-raw-file-key-and-its-in-place-migration.md)) takes the provider's 32 bytes as they are: pass them as `SqliteDatabaseOptions.RawKey` in place of the
derived password. It is not the same file key as the hex password made from those bytes, and a 64-character password is never
read as a raw key. An existing log moves across once, with `SqliteEventStore.MigrateToRawKeyAsync`.

## Choosing a provider for the current OS: `KeyProviderSelector` ([ADR-0083](../adr/0083-public-key-provider-selector.md))

`KeyProviderSelector.Select(KeyProviderSelectorOptions)` (package `Metatron.Sqlite`) is the shared, fail-closed choice
of provider for the running OS, so consumers do not each write their own copy of the switch. It replaces the
identical switch that consumers, and `samples/MetatronGameKit`, used to carry.

- **`Posture`.** The value `"unprotected"` (trimmed, any letter case) selects `UnprotectedFileKeyProvider` on every
  OS. Any other value, including null or blank, selects the OS keystore. Only that exact word weakens storage, so a
  typo cannot.
- **OS dispatch** runs under a direct `OperatingSystem.IsX()` check, which satisfies the platform analyzer (CA1416)
  and matches each provider's own constructor guard: Windows uses `DpapiKeyProvider(KeyDirectory)`, macOS
  `MacKeychainKeyProvider(MacKeychainService)`, Linux `LibsecretKeyProvider(LinuxSecretSchema)`. Any other OS throws
  `PlatformNotSupportedException`: it fails closed and never falls back silently.
- **Options.** `KeyDirectory` (required) is where the file providers keep their files (the DPAPI blob and the
  unprotected fallback); the OS-keystore providers ignore it. `MacKeychainService` and `LinuxSecretSchema` give this
  consumer's keys their own namespace in the shared keystore; null or blank means the provider's default (`"Metatron"`
  or `"org.metatron.keys"`). Set a distinct value per consumer to avoid collisions. `Posture` is whatever the consumer
  read from its **own** setting; Metatron never hard-codes a consumer's environment variable name. `LogSink` is passed
  to the unprotected provider, so its one-time insecurity warning
  ([ADR-0040](../adr/0040-insecure-key-provider-warns.md)) can reach the logs.
- **`Describe(options)`** returns a one-line summary of the choice, with no secrets, for startup diagnostics. The
  provider `Select` returns may be `IDisposable` (the Linux libsecret one); the caller owns its disposal.
  `ScopedKeyProvider` is not applied: a consumer that wants its keys isolated per project
  ([ADR-0076](../adr/0076-project-isolation-key-scope.md)) wraps the result itself.

## Revocation: `IRevocableKeyProvider` ([ADR-0061](../adr/0061-crypto-shred-dual-erasure-modes.md))

A provider may also implement `IRevocableKeyProvider : IKeyProvider` (in the core package), which adds
`bool CanRevoke { get; }` and `void RevokeKey(string name)`. This enables **propagating crypto-erasure**: destroying an
external key-encryption key (KEK) makes every copy of the data it wrapped unrecoverable (WAL, replicas, backups), not
only the local database. See
[metatron-crypto-shredding.md](./metatron-crypto-shredding.md#dual-erasure-modes-and-the-data-lifetime-matrix-adr-0061).

| Provider | Can revoke? | `RevokeKey` destroys |
| --- | --- | --- |
| `DpapiKeyProvider` | yes (`CanRevoke` is true) | the DPAPI-protected `.key` file |
| `MacKeychainKeyProvider` | yes | the Keychain item (`SecItemDelete`; `errSecItemNotFound` counts as success) |
| `LibsecretKeyProvider` | yes | the Secret Service item (`secret_password_clearv_sync`) |
| `DelegateKeyProvider` | only when built with the `(resolve, destroy)` constructor (`CanRevoke` is `destroy is not null`) | whatever the `Action<string> destroy` does (for example, disable or schedule deletion in a KMS or vault) |
| `UnprotectedFileKeyProvider` | no | nothing: the insecure fallback deliberately cannot revoke |
| `InMemoryKeyProvider` | no | nothing: a test double |

- **No mode flag.** The store mints a per-scope external KEK (and wraps the data key twice, `wrap_codec` = 3) for a
  new scope **only if** the configured payload provider is an `IRevocableKeyProvider` with `CanRevoke == true` at
  that moment. Choosing the provider **is** choosing the mode; there is no separate "propagating mode" flag.
- **`RevokeKey` semantics.** Revoking a key that is already gone succeeds, because "the key no longer exists" already
  holds. Absence is proven, never inferred: before the delete, DPAPI reads only the entry's own attributes and, for a
  link, its target, so a missing entry still goes on to the delete; and a folder-not-found
  counts as absence only when the key folder itself is missing and the nearest ancestor that exists is a directory (the
  same walk as a lookup). A DPAPI key file that is a link is refused and left in place, because deleting the link would
  leave whatever its target holds. The refusal names the file the link chain ends at as the one to delete, when the
  chain can be followed to a file; otherwise it says to follow every link to the final file, because an intermediate
  link is not the key. libsecret makes the lookup's check after every clear: an item still under the name, in
  a locked keyring or stored since, throws, and so does an empty search beside a collection that reads as locked or
  cannot be read, or beside collections that changed between the two reads. A real failure of the backing
  store surfaces (fail closed): the OS-keystore providers translate native failures into a `CryptographicException`
  (never a raw platform-call error), and `DelegateKeyProvider` lets the destroy delegate's own exception propagate
  unwrapped, because the consumer's error is the most actionable one (ADR-0031). The same key per name, and failing
  closed, stay the caller's job, as before.
- **Residual: KeePassXC's recycle bin.** In KeePassXC with its recycle bin on (the default), a revoke moves the item to
  the bin, where no Secret Service client can see it, so the libsecret revoke returns while the key stays restorable
  from KeePassXC. After a revoke, permanently delete that one recycled entry (or turn the recycle bin off for the
  database that holds Metatron keys). Emptying the whole bin would also destroy unrelated entries the owner may still
  need.
- **Residual: libsecret's file backend.** The collection reads always ask the session's D-Bus Secret Service, even
  where libsecret keeps the items in its own file backend, as it can in a Flatpak or Snap sandbox. There a locked or
  unreadable collection in the desktop service, which cannot hold these items, still makes a revoke, a lookup or a mint
  refuse, and a service the sandbox cannot reach makes every one refuse. Unlock the collection the message names and
  retry (ADR-0129).
- **The store's copy of the KEK.** The store **clones** the per-scope KEK it fetches for a wrap or unwrap into an
  array it owns, and zeros that array straight after use. The provider may return its own cached array by reference,
  so zeroing the returned array would wipe the provider's key. The KEK is never cached.
- **Warning: one keystore item per stream.** Propagating erasure mints **one external KEK per scope (stream)**. That
  is the standard envelope pattern for a KMS or vault, which is built for millions of keys, so a KMS or vault is the
  right backing for propagating erasure through `DelegateKeyProvider`. Behind an **OS keystore** (DPAPI, Keychain,
  libsecret) it means one keystore item per stream: fine for a store with few streams, but a store with many would
  flood the keystore. For many streams, use a KMS or vault through `DelegateKeyProvider`, not an OS keystore.
- **Warning: not portable.** Revocation backed by an OS keystore is not portable (ADR-0061). A backup restored on a
  **different machine** will not decrypt, because the per-scope KEK lives in the first machine's keystore. That is
  correct for erasure but a trap for a legitimate restore. For restore across machines together with propagating
  erasure, back it with a shared KMS or vault, not a per-machine OS keystore.

## Design decisions (within ADR-0014)

- **The providers live in `Metatron.Sqlite`.** The OS providers are pure platform calls with no new NuGet
  dependency, so a separate package would add publishing work and consumer version pins for nothing. Revisit only if
  a future provider needs a real vendor dependency.
- **Platform calls use `[LibraryImport]`**, which is source-generated; the older `DllImport` triggers SYSLIB1054,
  and warnings are errors here. The generator emits unsafe marshalling code, so the adapter's project sets
  `<AllowUnsafeBlocks>`; the core stays free of unsafe code.
- The insecure fallback is called `UnprotectedFileKeyProvider`, so nobody can choose it by accident.

## Verification status

- **Executed on each target OS.** `KeyProviderContractTests` runs the Keychain provider on macOS and the libsecret
  provider on Linux: they join `RunnableProviders` under `OperatingSystem.IsMacOS()` and `IsLinux()`, and write only
  under a unique `metatron-test-*` namespace that the test purges. The contract passed on both: mint once and the
  same key after, name isolation, the requested size, durability across instances, and rejection of an empty name.
  That run exercises the full success path: `SecItemAdd` and `SecItemCopyMatching` with the `kSec*` and
  CoreFoundation constants and `kCFStringEncodingUTF8` on macOS; `secret_schema_newv`,
  `secret_password_storev_sync` and `secret_password_lookupv_sync` over the GLib attribute table on Linux.

  | OS | Version | Provider | Result |
  | --- | --- | --- | --- |
  | macOS | 26.5.1 (build 25F80), arm64 | `MacKeychainKeyProvider` | pass, from an interactive Terminal with the login keychain unlocked |
  | Linux | Debian 13 (trixie), x86_64 | `LibsecretKeyProvider` | pass, under a headless `gnome-keyring` |
  | Windows | 11, x64 | `DpapiKeyProvider` | pass, in the standard suite |

- **Executed on Windows.** The contract over the in-memory, unprotected-file and DPAPI providers; the fail-closed
  platform guards of the macOS and Linux providers; and the difference between the unprotected provider (the file
  holds the key) and DPAPI (the file holds a protected blob).
- **Fail-closed, executed on both OS keystores.**
  - **macOS.** With the default Keychain locked, `SecItemAdd` returns OSStatus −128 and the provider throws
    `CryptographicException` ("failing closed … without OS-protected key material"). The contract tests for the
    success path fail in that state, and that failure is the proof.
  - **Linux.** With no reachable Secret Service the provider throws.
    `KeyProviderContractTests.Libsecret_fails_closed_without_a_secret_service` (`Category=FailClosed`) asserts it and
    exercises the `GError` path. It runs on its own, because it points D-Bus at a dead address, which would disturb
    the other tests.
- **Checked against the official documentation.** The native signatures: `SecItemAdd(CFDictionaryRef, CFTypeRef*)`,
  `SecItemCopyMatching` and the required generic-password keys (Apple developer documentation);
  `secret_password_storev_sync`, `secret_password_lookupv_sync` and `secret_schema_newv`, and that a password is
  NUL-terminated UTF-8 (GNOME libsecret documentation).
- **Constants confirmed by execution**, because the success path uses them: `errSecItemNotFound = -25300` (the
  first-request "not found" branch), `kCFStringEncodingUTF8 = 0x08000100` (every CFString the provider builds),
  `SECRET_SCHEMA_NONE = 0` and `SECRET_SCHEMA_ATTRIBUTE_STRING = 0` (schema creation), and the libsecret `GError`
  layout (the message at offset 8), which the Linux fail-closed test reads.
- **Not yet confirmed by execution: `errSecDuplicateItem = -25299`.** Only two processes racing to create the same key
  reach it. The value comes from Apple's `SecBase.h` header and carries little risk; confirming it needs an induced
  race between two processes.

**How to reproduce.** macOS needs an interactive session with the login keychain unlocked (a Terminal window), not a
headless SSH session. Linux needs a running Secret Service; on a headless machine, run the tests inside one:

```sh
dbus-run-session -- bash -c 'echo "" | gnome-keyring-daemon --unlock --components=secrets; <tests>'
```

Replace `<tests>` with the test command, and install `gnome-keyring`, `libsecret-1-0`, `libsecret-tools` and
`dbus-x11` first. On a machine with **no** Secret Service the provider fails closed, by design. The contract tests
write only under a throwaway `metatron-test-*` namespace and purge it afterwards (`security delete-generic-password`
on macOS, `secret-tool clear` on Linux), so they never touch real keys.
