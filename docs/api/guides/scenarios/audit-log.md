# An audit log someone can trust

You keep a record of what happened, such as an agent's actions, a ledger or a match history. You, or someone you
give the log to, must be able to check that nobody changed it afterwards. Metatron gives every log a hash chain, and
with a chain key the chain becomes something only a key holder can recompute.

The code comes from [sample 12](https://github.com/Architekt909/Metatron/tree/main/samples/12-hash-chain-verify)
and [sample 17](https://github.com/Architekt909/Metatron/tree/main/samples/17-verify-without-reading).

## How the chain works

Each stored event carries a hash computed over its own stored bytes and the hash of the event before it. Change one byte of
one event, and its hash no longer matches. Remove an event from the middle, and the next event's link breaks. A
separate head anchor records which event is the newest, so cutting events off the end is caught too.

Without a chain key, the chain uses plain SHA-256. It catches disk damage and any edit made without recomputing the
chain, but anyone who can edit the file can also recompute it. With a chain key, the chain uses HMAC-SHA256, a hash
that needs the key. Then only a key holder can change events and leave a chain that still verifies.

## Steps

### 1. Open the store with a chain key

Pass a key provider as `chainKeyProvider`. The store asks it for the chain key. In a new log, every event is chained
under that key as it is appended:

[!code-csharp[](../../../../samples/12-hash-chain-verify/Program.cs#scenario-keyed-store)]

The sample keeps the key in a plain file, which suits a demo. In production, keep it in the operating system's key
store. The key never enters the log.

### 2. Verify

<xref:Metatron.Sqlite.SqliteEventStore.VerifyIntegrity*> walks the chain and returns an
<xref:Metatron.Security.IntegrityReport>. Sample 12 edits row 3 directly with SQL, around the store, and then
verifies:

[!code-csharp[](../../../../samples/12-hash-chain-verify/Program.cs#scenario-verify)]

The report says the log is not valid and names sequence 3 as the first place it stops matching.

`VerifyIntegrity()` reads the whole log, so its cost grows with the log. For a check on every request or every
tick, pair two cheaper calls:

- <xref:Metatron.Sqlite.SqliteEventStore.VerifyHead> costs the same at any log size. It compares the newest event
  with the head anchor stored in the same file, so it catches a tail cut off inside the file.
- `VerifyIntegrity(watermark + 1)` checks only the events after the last point you verified. It catches a rewrite of
  any of them.

Neither call catches a rollback. If someone puts back an older copy of the whole file, such as a backup, that copy
is intact in itself: its head matches its own anchor, `VerifyHead` passes, and `VerifyIntegrity(watermark + 1)`
checks no rows. To catch it, keep the result of `VerifyHead` from your last clean check outside the database file,
and compare each new head with it. Sample 12 does this:

[!code-csharp[](../../../../samples/12-hash-chain-verify/Program.cs#scenario-head-check)]

It records the watermark after the clean check, then runs the same check on the live file and on a copy taken after
event 2. `VerifyHead` alone passes on the copy; the comparison with the watermark refuses it:

[!code-csharp[](../../../../samples/12-hash-chain-verify/Program.cs#scenario-rollback)]

Run this check when the store opens, before the first append. Once new appends carry the head past the watermark,
the check can no longer see that the events below it were replaced.

An edit at or below your watermark is caught only by a full `VerifyIntegrity()`. Keep that as a periodic backstop.

### 3. Verify from the command line

The `metatron` inspector checks the same chain without any code. For a keyed chain, put the hex-encoded chain key in
an environment variable and pass its name:

```sh
metatron verify ledger.db --chain-key-env METATRON_CHAIN_KEY
```

Add `--password-env VAR` when the file is encrypted. `verify` exits 0 when the log is intact and 3 when it found a
problem. Like `VerifyHead`, it passes an older but intact copy of the file. `metatron verify --head` prints the head
sequence: compare it with your watermark. It exits 9 when the chain is keyed and you gave no key, which is not reported as tampering. See
[Inspect a database](inspect-a-database.md) for the other codes.

## Let someone verify without reading

An auditor may need to check your log without seeing what is in it. Sample 17 combines three features for that:

- The payloads are encrypted, each stream under its own key, through a `payloadKeyProvider`.
- The file itself is not encrypted, so anyone can open it.
- The chain covers the stored, encrypted bytes, so checking it needs only the chain key.

The owner writes with both keys:

[!code-csharp[](../../../../samples/17-verify-without-reading/Program.cs#scenario-owner)]

The verifier opens the same file with the chain key only. The chain verifies, and a read fails with a clear error
instead of returning plaintext or garbage:

[!code-csharp[](../../../../samples/17-verify-without-reading/Program.cs#scenario-verifier)]

Hand out the chain key; keep the payload key.

## Pitfalls

- **Only the payload is encrypted.** The kind, stream id, timestamps, metadata and correlation ids are stored in
  plain text, and the verifier reads them. Keep secrets in the payload.
- **The chain proves integrity, not authorship.** Anyone with the chain key, the verifier included, can build a
  different log that also verifies. To prove to the public which log you wrote, record the chain's head somewhere
  outside your control, such as a git commit.
- **A log with no chain key verifies only against accidents.** Anyone who can edit the file can recompute an
  unkeyed chain.
- **Maintenance rewrites the chain.** Rewriting a payload or truncating old events goes through the guarded
  maintenance door, which re-chains the log, so `verify` passes afterwards. If you need a record that it happened,
  append an event that says so.
- **Not a compliance claim.** Nobody outside the project has audited the cryptography. Read the README section *What
  the cryptography does and does not give you* before you rely on it.

## Read next

- [Forget a user's data](forget-a-users-data.md): crypto-shredding keeps the chain intact.
- [Inspect a database](inspect-a-database.md): the `metatron` tool.
- The design: [ADR-0017](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0017-tamper-evident-hash-chain.md)
  (the hash chain) and
  [ADR-0026](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0026-verify-without-reading.md) (verify
  without reading).
