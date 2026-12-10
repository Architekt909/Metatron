# Replicate to durable storage and restore

Your app runs where the local disk does not last: a container, a cloud instance that is replaced on every deploy, a
laptop that may be lost. You want the log copied somewhere durable as it grows, and restored from there on the next
start. Metatron's durable replication does this inside the store, with no separate process.

The code comes from [sample 20](https://github.com/Architekt909/Metatron/tree/main/samples/20-durable-replication).

## How it works

SQLite in WAL mode writes every change to a write-ahead log file (`-wal`) beside the database. A background pump in
the store copies those bytes, as SQLite wrote them, to a replication sink: a folder, or any storage you write a sink
for. It copies bytes, not events, so the copy stays encrypted and the hash chain survives byte for byte.

The pump runs after appends, not during them. An append is durable on the local disk when it returns. The durable
copy follows shortly after.

## Steps

### 1. Configure a sink

Set `ReplicationSink` in the database options. <xref:Metatron.Sqlite.FileSystemReplicationSink> writes to a folder,
such as a mounted network volume:

[!code-csharp[](../../../../samples/20-durable-replication/Program.cs#scenario-replication-setup)]

Replication needs the default journal mode (WAL) and a database file on disk, not `:memory:`. Give the data source as
a plain path, not a SQLite `file:` URI. The store checks these when it opens and fails with a clear message.

### 2. Open the store with a notifier

The pump wakes up through the store's notifier, so a replicating store needs one:

[!code-csharp[](../../../../samples/20-durable-replication/Program.cs#scenario-replicating-store)]

The sample creates the notifier with `await using var notifier = new EventNotifier();` before the store. When the
store is disposed, the pump tries one last flush. If the sink refuses it, `Dispose` records the fault and returns
anyway, so the copy can be behind the file you are about to lose.

### 3. Check the copy at shutdown

Before the machine releases its disk, ask the closed store how far its last flush got:

[!code-csharp[](../../../../samples/20-durable-replication/Program.cs#shutdown-check)]

Let the disk go only when `IsFaulted` is false and `DurableSequence` equals `LastSequence`. Otherwise the events
above `DurableSequence` exist only on this disk.

### 4. Restore on start

Before you open the store, call `RestoreFromArchiveAsync` with the same options. It rebuilds the database file from
the newest complete copy in the sink. Then open the store and verify the chain:

[!code-csharp[](../../../../samples/20-durable-replication/Program.cs#scenario-restore)]

`RestoreFromArchiveAsync` returns `false` when the sink holds nothing to restore: start with a new log. It replaces an
existing database, so call it only when the local file is gone or you mean to replace it.

## Watch replication health

`store.GetReplicationStatus()` returns a <xref:Metatron.Sqlite.ReplicationStatus>: the sequence that is durable in the
sink, the local head, the lag between them, and any fault of the pump. It returns `null` when replication is off, so
"not replicating" never looks like "caught up". A pump fault never stops appends, so check this status in your health
endpoint or logs.

## Pitfalls

- **The same password on restore.** The restored file is the same ciphertext, so reopen it with the same `Password`
  or `RawKey` and the same key providers.
- **An incomplete copy fails closed.** If the sink lost frames that its manifest says it had, the restore throws
  `IncompleteRestoreException` instead of opening an older state.
- **A sink is not a backup of your keys.** The copy is useless without the keys. With a payload key provider that
  can revoke, that includes the external key of each stream, so read a payload back when you test a restore. See
  [Backups that restore](../essentials/backups.md). With a key provider that cannot revoke, a crypto-shred does not
  reach the copy. See [Forget a user's data](forget-a-users-data.md).
- **A blocked notifier callback delays replication.** The pump is woken by the same notifier as your own
  subscribers. See [React to new events](react-to-new-events.md).
- **A killed restore can leave a staged copy** named after the database with a `.tmp` ending. It holds the archive's
  data under the same keys. Delete it while no restore of that database runs.
- **Your own storage.** To replicate to a cloud store, implement <xref:Metatron.Sqlite.IDurableReplicationSink>.
  `FileSystemReplicationSink` is the worked example to follow.

## Read next

- [A database on a network share](network-share.md): when the database itself must live on a share.
- [Use your own key source](your-own-key-source.md): keys for a container with no key store.
- The design: [ADR-0029](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0029-durable-physical-replication.md),
  and the [replication spec](https://github.com/Architekt909/Metatron/blob/main/docs/specs/metatron-replication.md).
