# Opening and closing a store

Open one store per database file when your app starts, share it everywhere, and close it once when your app stops.
Close the parts that depend on the store before the store itself.

## The parts and how long each one lives

| Part | What it is | How long it lives |
| --- | --- | --- |
| Key provider | Gives the store its keys | The whole run of the app. Dispose it last, if it is `IDisposable`. |
| <xref:Metatron.Sqlite.SqliteConnectionFactory> | Describes the file, its key and its settings | One per store when you use a `RawKey`. |
| <xref:Metatron.Sqlite.SqliteEventStore> | Reads and writes the log | Open once at startup, close once at shutdown. |
| `Replayer`, `CatchUpPump`, `SqliteSnapshotStore`, `SqliteCheckpointStore` | Built on a store | Never longer than the store they were built on. |
| <xref:Metatron.EventNotifier> | Tells subscribers that the log moved | Created before the store, which takes it in its constructor. Closed before or with the store. |

## Open the store once and share it

Every member of `SqliteEventStore` is safe to call from many threads at once. Appends take turns on one writer
connection. In the default mode, each read uses its own connection, so a reader never blocks the writer. You do not need a lock
around the store, and you do not need one store per thread.

Each open connects to the file, checks its schema version, upgrades an older log, and fetches the keys. So open the
store once, not once per operation. This is the open from [Getting started](../getting-started.md):

[!code-csharp[](../../../../samples/00-getting-started/Program.cs#open)]

Things to know about the open:

- **The folder must exist.** The store creates the database file, but not its folder. A missing folder fails with
  <xref:Metatron.Sqlite.StoreOpenException> and `Failure` set to `CannotOpen`.
- **Expect files beside the database.** By default the store uses SQLite's write-ahead log, so `ledger.db-wal` and
  `ledger.db-shm` appear next to `ledger.db`. They are part of the database: never delete one of them on its own.
- **A raw-key factory opens once.** A factory with a `RawKey` erases its copy of the key when its store closes, or
  when the open fails. It cannot open the file again, so build a new factory for each open, as `OpenStore` does.
- **Keep connection pooling on.** `Pooling` is on by default. The samples turn it off only so that they can delete
  their temporary folders at the end.
- **Use a local disk.** The write-ahead log is not safe on a network file system. A store that detects a network
  share refuses to open in that mode. [Sample 18](https://github.com/Architekt909/Metatron/blob/main/samples/18-network-filesystem/Program.cs)
  shows the settings for a network share.
- **A reader that must change nothing** can open with `ReadOnly = true`. Every write then throws
  <xref:Metatron.Sqlite.StoreReadOnlyException>, and no key is created.

## Close the store

`Dispose` (or `DisposeAsync`) closes the store. In this order, it:

1. stops new appends;
2. ships the last changes to the replication sink, if you configured one ([Backups that restore](backups.md));
3. waits for running notifier callbacks to finish;
4. closes the connections and releases the file;
5. erases its copies of the keys from memory.

After that, an append throws `ObjectDisposedException`. Calling `Dispose` a second time does nothing.

In an async app, use `await using` or `DisposeAsync`. It does the same steps, but awaits the replication flush
instead of blocking a thread on it.

## Close the parts in the right order

Close the parts in the reverse order of how they depend on each other:

1. subscriptions to the notifier;
2. the notifier;
3. the store;
4. the key provider.

The notifier delivers on a background thread, so a callback can still be running when you start to shut down. A
callback that reads a closed store would fail. Two things prevent that: `EventNotifier.DisposeAsync` waits for
every pending callback and then stops, and the store's own `Dispose` drains the notifier before it closes. Sample 08
wires a view that updates itself on every append:

[!code-csharp[](../../../../samples/08-notifier/Program.cs#subscribe)]

and closes it in a `finally` block, so the order holds even when an append throws:

[!code-csharp[](../../../../samples/08-notifier/Program.cs#teardown)]

Calling `DisposeAsync` on a notifier that is already closed does nothing, so the `finally` block is safe on every
path.

The deeper reasons are in
[ADR-0038](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0038-zero-key-material-on-dispose.md)
(erasing keys on close),
[ADR-0049](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0049-store-drains-notifier-on-dispose.md)
(the store drains the notifier) and
[ADR-0082](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0082-async-store-close.md) (closing in async
code).
