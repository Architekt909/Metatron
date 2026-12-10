# Keys and where they live

Every encrypted Metatron database depends on its keys. Whoever holds the keys can read the data, and without them
nobody can, you included. Get every key from a key provider, never from your source code, and decide early where
the keys live on each machine you run on.

## The keys a store uses

A store can use up to three keys. Each one has a name, and the key provider keeps it under that name:

| Key | Its name | What it protects | When you need it |
| --- | --- | --- | --- |
| The file key | You choose it, for example `ledger-db` | The whole database file: events, snapshots, checkpoints | For an encrypted file on disk, which is the default |
| The chain key | `metatron-chain` | The tamper-evident hash chain: only a holder of the key can change rows and repair the chain | When you pass `chainKeyProvider` (recommended) |
| The payload master key | `metatron-payload-master` | Per-stream payload encryption, which lets you forget one stream by destroying its key | When you pass `payloadKeyProvider` |

None of these keys is ever written into the database. With payload encryption on, each stream also gets its own
data key, and the database stores it only wrapped (encrypted) by the payload master key.

## Where keys come from: a key provider

A key provider (<xref:Metatron.IKeyProvider>) has one job. The first time you ask for a name, it creates a random
key, stores it, and returns it. Every later request for that name returns the same key. Metatron ships these:

| Provider | Platform | Where the key is kept |
| --- | --- | --- |
| <xref:Metatron.Sqlite.DpapiKeyProvider> | Windows | A file per key in a folder you choose, protected with DPAPI (the Windows Data Protection API) for the current Windows user |
| <xref:Metatron.Sqlite.MacKeychainKeyProvider> | macOS | An item in the user's Keychain, under a service name you choose |
| <xref:Metatron.Sqlite.LibsecretKeyProvider> | Linux | A secret in the Secret Service (for example GNOME Keyring), under a schema name you choose |
| <xref:Metatron.Sqlite.DelegateKeyProvider> | Any | Wherever your own function gets it: an environment variable, a vault, a key management service |
| <xref:Metatron.Sqlite.UnprotectedFileKeyProvider> | Any | A plain file per key. Anyone who can read the folder can read the keys. The name is the warning. |

<xref:Metatron.Sqlite.KeyProviderSelector> picks the right operating system provider for you. This is the call from
[Getting started](../getting-started.md):

[!code-csharp[](../../../../samples/00-getting-started/Program.cs#keys)]

- **The posture.** `Posture` is a value your app reads from its own setting. Only the word `"unprotected"` selects
  the plain-file provider. Null, blank or any other value selects the operating system's key store, so a typo can
  never weaken where your keys live. On an operating system with no supported key store, `Select` throws
  `PlatformNotSupportedException`.
- **Your own names.** The Keychain and the Secret Service are shared by every program the user runs. Give your app
  its own `MacKeychainService` and `LinuxSecretSchema`, so that two apps never read each other's keys. To keep
  several projects apart inside one app, wrap the provider in <xref:Metatron.Sqlite.ScopedKeyProvider>.
- **Disposal.** The Linux provider holds a native handle and is `IDisposable`. The others are not. The `using var`
  line disposes the provider when it is disposable and does nothing when it is not.

## The file key: RawKey or Password

The file key goes into <xref:Metatron.Sqlite.SqliteDatabaseOptions>, in one of two ways:

- **`RawKey`** takes exactly 32 random bytes and uses them as the cipher key directly. Use it with a key provider,
  as Getting started does. It is the faster choice, because it skips the key derivation that a password costs on
  every connection.
- **`Password`** takes a passphrase and derives a key from it. Use it when a person types the secret.

A database created with a `Password` does not open with a `RawKey`. Convert it once with
<xref:Metatron.Sqlite.SqliteEventStore.MigrateToRawKeyAsync*>.

A file opened with neither is refused: the factory throws `InvalidOperationException` rather than write your
events in clear text. To store a file unencrypted on purpose, set `AllowUnencryptedAtRest = true`. An in-memory
database (`:memory:`) needs no key.

## A wrong key

A wrong key fails when the store opens, before any event is read. The store throws
<xref:Metatron.Sqlite.StoreOpenException> with `Failure` set to `NotADatabaseOrWrongKey`:

[!code-csharp[](../../../../samples/02-encrypted-at-rest/Program.cs#wrong-key)]

SQLite cannot tell a wrong key from a file that is not a database: both look like random bytes. So the error names
both causes.

## A missing key

`GetOrCreateKey` creates a key whenever it finds none. For a new database that is what you want. For a database
that already exists, a new key is a wrong key: the store refuses to open, and the data stays locked until the
original key comes back. This happens when the key store was reset, when the app runs as another user, or when a
key folder sits on a disk that is not mounted.

A program that must only ever read existing keys (a reader of another machine's log, or a service that must never
start a second history by accident) can refuse to create keys:

- Set `NeverMintKeys = true` in the options. The store then fetches the chain key and the payload keys without
  creating them. A key that does not exist throws <xref:Metatron.Sqlite.StoreKeyMissingException>, which names the
  key, and nothing is created.
- Your code fetches the file key before the store exists, so the option cannot cover it. Fetch it with
  <xref:Metatron.IKeyLookup.TryGetKey*> (for a `RawKey`) or
  <xref:Metatron.Sqlite.SqliteDatabaseKey.GetExistingPassword*> (for a `Password`). Every shipped provider
  supports the lookup; `DelegateKeyProvider` does when you give it a lookup function too.
- `ReadOnly = true` turns on `NeverMintKeys` as well, and refuses every write.

## A locked or absent key store

When the key store is locked or cannot be reached, the provider throws `CryptographicException`. It never falls
back to a weaker store by itself. You meet this where there is no unlocked key store:

- a Linux server, container or WSL session with no Secret Service running, or with the libsecret library missing;
- a Mac reached over SSH, where the Keychain can be locked.

There are two ways forward. The better one is a key source you control, through
<xref:Metatron.Sqlite.DelegateKeyProvider>. Sample 19 derives one key per name from a single secret that the
deployment injects as an environment variable:

[!code-csharp[](../../../../samples/19-delegate-key-provider/Program.cs#resolver)]

[!code-csharp[](../../../../samples/19-delegate-key-provider/Program.cs#provider)]

Your function must keep the two promises every provider keeps: the same name always returns the same key, and a
missing secret throws instead of returning a substitute.

The other way is the `"unprotected"` posture, which keeps the keys in plain files. Anyone who can read that folder
can read the database. Use it only where the threat model accepts that, such as a throwaway test machine.

## Keep the keys safe, and keep a copy you can reach

- A key in an operating system key store stays with that user, normally on that machine. A copy of the database
  moved to another machine or user does not open there without the key. Plan for this before you depend on it: a database you must restore
  elsewhere needs a key you can reach elsewhere, such as one from a vault through `DelegateKeyProvider`.
- A backup of the database is only as useful as the key that opens it. [Backups that restore](backups.md) covers
  this.
- Read [What the cryptography does and does not give you](https://github.com/Architekt909/Metatron#what-the-cryptography-does-and-does-not-give-you)
  before you rely on the encryption.

The deeper reasons are in the design records:
[ADR-0014](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0014-cross-platform-key-providers.md) (the
providers), [ADR-0083](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0083-public-key-provider-selector.md)
(the selector) and
[ADR-0100](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0100-a-key-lookup-that-never-mints.md) (reading
keys without creating them).
