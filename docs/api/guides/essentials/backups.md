# Backups that restore

A backup is worth what its restore gives back. Metatron's backup is durable replication: as events are appended,
the store copies the encrypted database to storage you choose, and on a new or wiped machine it rebuilds the
database from that copy. A restore also needs the keys, which the copy does not hold, so plan where the keys come
from before you need them.

## Replicate as you write

Set `ReplicationSink` in <xref:Metatron.Sqlite.SqliteDatabaseOptions>, and give the store an
<xref:Metatron.EventNotifier>. Each append wakes a background pump, which copies the new bytes of SQLite's
write-ahead log to the sink.
[Sample 20](https://github.com/Architekt909/Metatron/blob/main/samples/20-durable-replication/Program.cs) uses a
folder as the sink:

[!code-csharp[](../../../../samples/20-durable-replication/Program.cs#replicating-options)]

[!code-csharp[](../../../../samples/20-durable-replication/Program.cs#replicate)]

What to know:

- **The copy is encrypted.** The pump copies SQLite's own encrypted pages, never the decoded events. The copy is as
  unreadable as the database file, and the tamper-evident chain survives it unchanged.
- **Closing the store tries to make the copy current.** `Dispose` sends the last changes before it closes the file,
  and appends made after `Dispose` begins are refused. But if the sink refuses that last send, for example because
  its volume is full, `Dispose` records the fault and returns anyway. So check the closed store before you let the
  local disk go (next section).
- **The sink is a port.** <xref:Metatron.Sqlite.FileSystemReplicationSink> writes to a folder, such as a mounted
  durable share. For cloud storage, implement <xref:Metatron.Sqlite.IDurableReplicationSink> over it.
- **Watch the lag.** `store.GetReplicationStatus()` returns how far the copy is behind the log (`Lag`), and whether
  the pump has failed (`IsFaulted`, `FaultMessage`). It returns null when replication is off.
- **The requirements.** Replication needs the write-ahead log (the default journal mode), a file path (not
  `:memory:` and not a `file:` URI), and a notifier on the store. The store checks each one when it opens and
  throws if one is missing.

## Check the copy before you release the disk

On a machine whose disk is wiped at shutdown, the local file is the only full copy until the sink has it. After
`Dispose`, the store still answers `GetReplicationStatus()` from what its close recorded:

[!code-csharp[](../../../../samples/20-durable-replication/Program.cs#shutdown-check)]

Release the disk only when `IsFaulted` is false and `DurableSequence` equals `LastSequence`. Otherwise the events
above `DurableSequence` exist only on this disk: keep it, fix the sink, and copy the file before the machine goes.

## Restore

On a machine whose database is gone, call <xref:Metatron.Sqlite.SqliteEventStore.RestoreFromArchiveAsync*> with
the same options, then open the store and check the chain:

[!code-csharp[](../../../../samples/20-durable-replication/Program.cs#restore)]

- It returns `false` when the sink holds nothing to restore. Start a new database then.
- It replaces the database at the path, so call it only where the database is missing or wiped, such as at boot on
  a machine whose disk was cleared.
- It refuses a copy that is shorter than the sink's own record of what was shipped, with
  <xref:Metatron.Sqlite.IncompleteRestoreException>, rather than come back at an older state without telling you.
- After it returns, open the store, call `VerifyIntegrity()`, and read a payload back. `VerifyIntegrity()` checks the
  stored ciphertext only, so a row changed in storage fails there, but it needs no payload key. Only a read that
  decrypts a payload proves that this machine can reach the payload keys.

## The keys are not in the copy

The copy holds encrypted bytes only. To open and read the restored database you need, from the same sources:

- the file key (the `Password` or `RawKey`);
- the chain key, if you use one;
- the payload master key, if you encrypt payloads;
- with a payload key provider that can revoke keys, also the external key of each stream and of each labelled part
  of a stream. That provider holds one such key per stream (named `metatron-scope-kek:` and the stream id) and per
  label (named `metatron-label-kek:`, then the stream id's length, the stream id and the label). A stream whose external key is gone cannot be read,
  even with every other key in place.

A key kept in one machine's operating system key store does not travel to a new machine. If you must restore on
another machine, get the keys from a source you can reach from there, for example a vault through
`DelegateKeyProvider` ([Keys and where they live](keys.md)). Test a restore on a clean machine before you rely on
it, and in that test read an encrypted payload back, not only `VerifyIntegrity()`.

## What is not a backup

- **A cold archive** (`Maintenance.ArchiveSegment`) writes a range of events to a separate file, compressed, as
  plain text. It is for keeping old events outside the live database. It does not restore a store, and on an
  encrypted store it refuses to run until you pass `allowPlaintextExport: true`, because the file holds your data in
  clear text.
- **A snapshot** saves one projection's state. It speeds up a rebuild, but the events stay the source of truth.

For an unencrypted database only, the external tool Litestream also works; Metatron's
[Litestream page](https://github.com/Architekt909/Metatron/blob/main/docs/backup-litestream.md) explains the limits.
Litestream cannot read an encrypted database.

The deeper reasons are in
[ADR-0029](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0029-durable-physical-replication.md) (durable
replication and restore).
