# Errors and what to do

Metatron fails closed: when something is wrong, it throws and changes nothing, rather than guess. Each error has its
own type, a message that says what to do, and properties that say why. Branch on the type and its properties,
never on the message text.

## Catch the precise type

Most of these types derive from a common .NET exception, so an older `catch (InvalidOperationException)` still
catches them. Catch the precise type first: a broad catch also swallows unrelated bugs. A `when` filter on a
property picks one case:

[!code-csharp[](../../../../samples/18-network-filesystem/Program.cs#network-guard)]

## When you open a store

| Exception | What it means | What to do |
| --- | --- | --- |
| <xref:Metatron.Sqlite.StoreOpenException>, `Failure` = `NotADatabaseOrWrongKey` | The key is wrong, or the file is not a Metatron database. SQLite cannot tell these apart. | Check that the key provider returns the key this file was written with, and that the path names the right file. See [Keys and where they live](keys.md). |
| `StoreOpenException`, `Failure` = `CannotOpen` | The folder is missing, a folder sits where the file should be, the process may not use the path, or another program has locked the file. On Windows, `FileAccessCause` says `Locked` or `PermissionDenied`. | Create the folder or fix the permissions. For `Locked`, retry once the other program (often a backup, sync or antivirus tool) lets go. |
| `StoreOpenException`, `Failure` = `NetworkFilesystem` | The file is on a network share, where the write-ahead log can corrupt it. | Use a local disk, or the settings for a network share in [sample 18](https://github.com/Architekt909/Metatron/blob/main/samples/18-network-filesystem/Program.cs). |
| `StoreOpenException`, `Failure` = `RecoveryRequired` | A read-only open found a log that an interrupted writer left behind. | Open it once without `ReadOnly`, from the program that writes it. |
| `InvalidOperationException` from `SqliteConnectionFactory` | A file on disk has no `Password` or `RawKey`, and you did not allow an unencrypted file. | Give it a key. Set `AllowUnencryptedAtRest = true` only for data that may sit on disk in clear text. |
| <xref:Metatron.Sqlite.StoreSchemaVersionException> | A newer release of Metatron wrote this log. | Update your Metatron packages. The open wrote no event. |
| `CryptographicException` | The key store is locked or cannot be reached, such as a Linux machine with no Secret Service. | Unlock the key store, or use a key source that works there. See [Keys and where they live](keys.md). |
| <xref:Metatron.Sqlite.StoreKeyMissingException> | You opened with `NeverMintKeys` or `ReadOnly`, and a key the log needs does not exist. `KeyName` names it. | Restore the key, or open as the user or on the machine that holds it. Nothing was created. |
| `PlatformNotSupportedException` from `KeyProviderSelector.Select` | This operating system has no supported key store. | Use `DelegateKeyProvider`, or the `"unprotected"` posture where plain key files are acceptable. |

## When you append

| Exception | What it means | What to do |
| --- | --- | --- |
| <xref:Metatron.ConcurrencyException> | Another writer appended to the stream after you read its version. Nothing was written. | Reload, decide again, retry with the new version. See [Two writers, one stream](concurrency.md). |
| <xref:Metatron.StoreBusyException> | Another connection, usually in another process, held the lock longer than `BusyTimeoutMs`. Nothing was written. | Wait and retry the same call. Raise `BusyTimeoutMs` if long waits are normal for you. |
| <xref:Metatron.Sqlite.StoreFileAccessException> | The operating system refused a read or write of the database files after the open. `Cause` says `Locked`, `PermissionDenied` or `NotDetermined`. | Retry only for `Locked`. For `PermissionDenied`, fix the file or folder permissions. |
| `ArgumentException` | The `EventData` is not valid, for example an empty `StreamId` or `Kind`. The message names the field. | Fix the code that builds the event. |
| `InvalidOperationException` | You appended to a stream whose key was destroyed (crypto-shredded). A forgotten stream takes no new events. | Write to another stream. |
| <xref:Metatron.Sqlite.StoreReadOnlyException> | The store was opened with `ReadOnly`. | Write from the program that owns the log. |
| <xref:Metatron.Sqlite.StoreChainMismatchException> | The newest events do not match this store's chain key: the file was changed outside the store, or it was written under another chain key. Nothing was written. | Copy the file aside and check it with `VerifyIntegrity` under the chain key that wrote it. Re-chain it only when you changed the key on purpose. |
| `ObjectDisposedException` | The store is closed. | Keep the store open for as long as anything uses it. See [Opening and closing a store](open-and-close.md). |

## When you read or rebuild

| Exception | What it means | What to do |
| --- | --- | --- |
| <xref:Metatron.Projections.TruncatedHistoryException> | A rebuild needs events that maintenance removed, and no snapshot covers them. | Rebuild from a snapshot: pass the snapshot store to `RebuildTo`, or use `RebuildFromSnapshot`. |
| <xref:Metatron.Snapshots.SnapshotStateVersionMismatchException> | A snapshot was saved by an older shape of the projection. | Rebuild the projection from the events, then save a new snapshot. |
| `InvalidOperationException` from `CatchUpPump.RunToHead` | The saved checkpoint is ahead of the projection, so pumping would skip events. | Restore or rebuild the projection to the checkpoint first. See [Folding state with projections](projections.md). |
| `InvalidOperationException` on a read | A payload is encrypted per stream, and the store was opened without the `payloadKeyProvider`. | Open the store with the same payload key provider that wrote the log. |

## When you restore a backup

| Exception | What it means | What to do |
| --- | --- | --- |
| <xref:Metatron.Sqlite.IncompleteRestoreException> | The newest copy in the replication sink falls short of what its manifest says was shipped. The restore refused it, rather than bring back an older state. | Check the sink's storage for missing or damaged files. See [Backups that restore](backups.md). |
| `StoreOpenException` | The restored copy does not open with these options, for example a wrong key. | Restore with the same key as the database that was replicated. |

Every member's own list of exceptions is in the API reference, for example on <xref:Metatron.Sqlite.SqliteEventStore>.
