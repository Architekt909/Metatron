# Forget a user's data

A user asks you to delete their data, or a player deletes a profile. The log is append-only, so you cannot remove
their events without breaking the history. Instead, you destroy the key their events are encrypted under. This is
called crypto-shredding: the events stay in the log, but nobody can read their payloads again.

The code comes from [sample 13](https://github.com/Architekt909/Metatron/tree/main/samples/13-crypto-shredding).

## Steps

### 1. Encrypt payloads per stream from the start

Pass a key provider as `payloadKeyProvider`. The store then encrypts every payload with AES-256-GCM under a data
key of its own stream. Each data key is stored in the database, wrapped by a master key from your key provider.

[!code-csharp[](../../../../samples/13-crypto-shredding/Program.cs#scenario-payload-store)]

Give each user their own stream (for example `user-42`), because the stream is what you can forget. Shredding works
only for payloads that were encrypted this way when they were appended.

### 2. Shred the stream's key

Call `Maintenance.ShredStreamKey` with the stream id:

[!code-csharp[](../../../../samples/13-crypto-shredding/Program.cs#scenario-shred)]

After the shred:

- Reads of the stream return the marker `{"metatron.shredded":true}` for each payload, never garbage.
  `ShreddedPayload.IsShredded` tests for it.
- The envelope of each event stays readable: sequence, stream id, kind and timestamps.
- A new append to the stream fails with an `InvalidOperationException`. Write to a new stream instead.
- Other streams are untouched.
- The hash chain still verifies, because the chain covers the stored ciphertext and the shred does not change it.

## How far the shred reaches

The key provider that was in place when the stream's key was created decides that. There is no flag.

- **A stream created under a provider that cannot revoke** (a plain-file provider, for example) gets a local shred.
  The shred destroys the key in this database file. Copies of the file, such as replicas, backups and the
  write-ahead log, keep their own wrapped key and stay readable. You erase each copy yourself. In return, a backup
  stays self-contained.
- **A stream created under a revocable provider** (a `DelegateKeyProvider` over a key management service or vault,
  or an operating system key store) has its key also wrapped under an external key, one per stream.
  `ShredStreamKey`, on a store opened with that provider, then also revokes that external key, so every copy
  becomes unreadable at once.
- **Turning on revocation later does not cover old streams.** A stream whose key was created before the provider
  could revoke has no external key. `ShredStreamKey` on it is a local shred only, and it does not say so: a backup
  taken before the shred still reads the stream. The offline re-key, `SqliteEventStore.RekeyAsync` with a revocable
  provider as the new one, wraps the existing stream keys under external keys in the re-keyed file. Copies made
  before the re-key keep the old wrapping, so a later revoke does not reach them.

To require a shred that reaches every copy, call `Maintenance.RevokeScopeKey` instead. It throws
`RevocationNotSupportedException` and shreds nothing when it cannot reach the copies. Its `Reason` is
`ProviderNotRevocable` when the provider cannot revoke, and `ScopeNotEscrowed` when the stream has no external key,
such as a stream created before revocation was turned on.

To forget part of a stream instead of all of it, append those events with an `EventData.KeyScope` label. Then
`Maintenance.ShredKeyScope(streamId, keyScope)` makes only the events with that label unreadable.

## Pitfalls

- **Secrets in the envelope.** Only the payload is encrypted. The stream id, kind, timestamps, metadata and
  correlation ids stay in plain text after a shred. Do not put a name or an email address in a stream id.
- **Copies you made yourself.** A plaintext archive exported before the shred, or a snapshot of yours that holds the
  payload, is not reached by any shred. Erase those yourself.
- **Another store already open on the same file** can still read through a key it has cached. Its appends read the
  key row and fail closed.
- **Not a compliance guarantee.** European data-protection regulators hold that encrypted personal data is still
  personal data, so destroying a key alone may not be enough for erasure under the GDPR. Crypto-shredding is defense
  in depth. `Maintenance.RewritePayload` is the hard-delete companion: it rewrites the stored payload through the
  guarded maintenance door.
- **Record the forgetting.** Append an event that says the stream was shredded, so the shred itself is in the
  audit trail.

## Read next

- [An audit log someone can trust](audit-log.md): why the chain survives the shred.
- [Use your own key source](your-own-key-source.md): a `DelegateKeyProvider` over your own vault.
- The data-lifetime table in the
  [crypto-shredding spec](https://github.com/Architekt909/Metatron/blob/main/docs/specs/metatron-crypto-shredding.md)
  lists where each copy of the data lives and how to erase it.
- The design: [ADR-0018](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0018-crypto-shredding-per-stream-keys.md).
