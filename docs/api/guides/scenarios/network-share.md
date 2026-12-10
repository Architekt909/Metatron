# Put the database on a network share

Your only persistent storage is a network share: an SMB or CIFS share, an NFS mount, or a cloud file share mounted
into a container. SQLite's default journal mode, WAL, is not safe there. This page shows the settings that are, and
the guard that stops you from using WAL on a share by mistake.

The code comes from [sample 18](https://github.com/Architekt909/Metatron/tree/main/samples/18-network-filesystem).

## Why WAL is unsafe on a share

In WAL mode, SQLite coordinates the writer and the readers through a shared-memory file (`-shm`). A network file
system does not provide shared memory, so WAL over a share can corrupt the database without any error. The SQLite
documentation says so too: WAL does not work over a network file system.

## Steps

### 1. Use one writer with a rollback journal and exclusive locking

Set `JournalMode` to `Truncate` and `LockingMode` to `Exclusive`:

[!code-csharp[](../../../../samples/18-network-filesystem/Program.cs#scenario-network-profile)]

With exclusive locking, the one connection holds the database lock for as long as it is open, and no other
connection or process can open the file. The store therefore sends its reads through that same connection. This
fits one long-lived process that owns the database.

The hash chain does not depend on the journal mode, so `VerifyIntegrity` works the same way.

### 2. Let the guard catch a mistake

If `JournalMode` is `Wal` and the store detects that the path is on a network file system, it refuses to open. It
throws a <xref:Metatron.Sqlite.StoreOpenException> whose `Failure` is `NetworkFilesystem`, and the message names
the fix:

[!code-csharp[](../../../../samples/18-network-filesystem/Program.cs#scenario-wal-guard)]

On Windows, a UNC path (`\\server\share\...`) or a network drive is detected. On Linux and macOS, the mount's file
system type is checked against known network formats such as NFS and SMB. The sample shows the guard on Windows only,
because elsewhere detection needs a real network mount.

## Pitfalls

- **Detection fails open.** If the check cannot tell, or the file system is one it does not know, it treats the
  path as local and allows WAL. Set `FailClosedOnNetworkProbeError = true` to refuse when the check itself fails.
  Do not rely on the guard alone: choose the journal mode on purpose.
- **The opt-out.** `AllowWalOnNetworkFilesystem = true` opens WAL on a share anyway, with a warning to the options'
  `LogSink` if you set one. Use it only if you know your share is safe for it.
- **No second reader.** With exclusive locking, the `metatron` inspector and other processes cannot open the file
  while your process holds it.
- **Reads wait for writes.** All reads use the writer's connection, so a read waits while an append runs.
- **Replication needs WAL.** Durable replication copies the WAL, so it does not work with this profile. Choose one:
  a database on the share, or a local database replicated to the share. See
  [Replicate to durable storage](replicate-and-restore.md).

## Read next

- [Replicate to durable storage](replicate-and-restore.md): keep the database local and copy it to the share.
- The design: [ADR-0028](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0028-configurable-journaling-network-fs-guard.md).
