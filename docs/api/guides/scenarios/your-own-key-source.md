# Use your own key source

Your app runs where there is no operating system key store, such as a container, a CI job or a server with no
desktop keyring. But your platform already hands you a secret: an environment variable, a vault, a key management
service. <xref:Metatron.Sqlite.DelegateKeyProvider> turns any function that returns key bytes into a key provider,
so you do not have to write a provider class.

The code comes from [sample 19](https://github.com/Architekt909/Metatron/tree/main/samples/19-delegate-key-provider).

## What a key provider must do

Metatron asks a key provider for keys by name, such as `metatron-chain` for the hash chain. Whatever backs the
provider must keep two promises:

- **The same name always gives the same key.** The file's encryption, the chain and the payload keys all depend on
  it. A different key on the next start means the data cannot be read, or the chain no longer verifies.
- **It fails closed.** If the secret is missing, throw. Never return a made-up key.

The OS key store providers keep these promises themselves. With a `DelegateKeyProvider`, your function keeps them.

## Steps

### 1. Write the resolver

The sample reads one 256-bit master secret from an environment variable and derives a separate key for each name
with HKDF (the HMAC-based key derivation function in `System.Security.Cryptography`). The same master and name
always give the same key:

[!code-csharp[](../../../../samples/19-delegate-key-provider/Program.cs#scenario-resolver)]

It throws with a message that names the variable when the secret is missing, is not base64, or decodes to fewer
than `MasterSecretBytes` (32) bytes. Check the length yourself: HKDF accepts any input, even zero bytes, so a
setting of only spaces would otherwise give keys that anyone can compute.

### 2. Hand it to the store

One provider can serve every role, because the store asks for each key under its own name:

[!code-csharp[](../../../../samples/19-delegate-key-provider/Program.cs#scenario-delegate-store)]

The provider checks what your function returns. A null result, or one of the wrong size, throws an
`InvalidOperationException` that says what went wrong. Exceptions your function throws pass through unchanged.

## Pitfalls

- **Rotating the master secret.** Every derived key changes with it, so existing data no longer opens. Rotating a
  secret is a re-key, not a configuration change.
- **The file password.** The sample passes a fixed `Password` to keep the demo short. In production, get that from
  your secret source too, never from source code.
- **Logging the secret.** Do not print the variable or the derived keys, even while you debug.
- **Propagating erasure.** A plain `DelegateKeyProvider` cannot revoke keys, so a crypto-shred stays local to one
  database file. A `DelegateKeyProvider` wired to a vault with a destroy delegate can revoke, and then a shred
  reaches every copy. See [Forget a user's data](forget-a-users-data.md).
- **Keys on a shared machine.** If several apps share one key source, wrap the provider in
  <xref:Metatron.Sqlite.ScopedKeyProvider> to give each app its own key names.

## Read next

- [Replicate to durable storage](replicate-and-restore.md): a container that restores its database on start.
- The key providers spec, with the contract every provider keeps:
  [metatron-key-providers.md](https://github.com/Architekt909/Metatron/blob/main/docs/specs/metatron-key-providers.md).
- The design: [ADR-0031](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0031-delegate-key-provider.md).
