# ADR-0101 - A read-only open of an event store

**Status:** Accepted
**Date:** 2026-11-09
**Builds on:** ADR-0001 (the log is the source of truth), ADR-0025 (the head anchor), ADR-0028 (journaling and the network
guard), ADR-0029 (durable replication), ADR-0035 (fail-closed encryption at rest), ADR-0100 (a key lookup that never
mints). Ships in Metatron 0.52.0.

## Context

A consumer's background sweep opens other projects' encrypted logs only to read them. A `SqliteEventStore` open applied
the tracked migrations (`SqliteMigrator`) and adopted a head anchor, and a writer connection can checkpoint the write-ahead
log (WAL). So a reader that opened an older project's log silently upgraded and rewrote it, which can break that project's
own older build. ADR-0100 stopped the same reader from minting keys; nothing stopped it from writing the database.

## Decision

1. **An option, `SqliteDatabaseOptions.ReadOnly`, beside `NeverMintKeys`.** The engineering call is an option rather than a
   separate factory or store type, for three reasons. Every connection the store opens goes through one
   `SqliteConnectionFactory`, so one setting reaches the long-lived connection, each per-operation read connection and the
   pool. The option composes with what a reader already passes (`Password`, `AllowUnencryptedAtRest`, a key provider).
   And the store stays one type: a read-only store still implements the read ports consumers already hold. The cost is
   that `Append` still exists on the type and is refused at run time; the spec asks for exactly that, a clear error.

2. **Every connection opens with `SQLITE_OPEN_READONLY`** (`Mode=ReadOnly`), with no `CREATE`. A path that does not exist
   fails with `StoreOpenException` (`CannotOpen`) naming the path, never a new empty log. On the connection the store
   sets `SQLITE_DBCONFIG_NO_CKPT_ON_CLOSE`, because the last connection to a WAL database would otherwise be the one to
   checkpoint it; the read-only handle already cannot take the exclusive lock that checkpoint needs (measured below),
   and the option states the contract instead of resting it on that detail. None of the writer pragmas run: in
   particular `journal_mode`, which fails with "attempt to write a readonly database" on a log kept in another mode. The
   first page access is `PRAGMA user_version` inside the factory's own try, so a wrong or missing key is
   `StoreOpenException` with `NotADatabaseOrWrongKey`, as on the writable path.

3. **No migration, no head-anchor adoption.** The open reads `PRAGMA user_version` and throws
   `StoreSchemaVersionException` unless it equals the number of migrations this release has, naming the store path, the
   version found and the version supported, with a remedy for each direction. The check runs before any key is asked
   for and before any other query. A newer schema is refused because a later migration may have changed what the reads
   expect; an older one because it lacks tables and columns the reads need. A version of 0 is an empty file.

4. **Implies `NeverMintKeys`.** `factory.NeverMintKeys` is true when `ReadOnly` is, so a missing key is
   `StoreKeyMissingException` and a provider that cannot look up is refused at the open (ADR-0100). The database password
   is still derived by the composition, so a reader uses `SqliteDatabaseKey.GetExistingPassword` for it.

5. **Every write is refused with `StoreReadOnlyException`, before it does anything.** The three synchronous `Append`
   overloads refuse first, ahead of the empty-batch shortcut and of argument validation; the async twins run through them
   and fault their tasks. `ExecuteWrite` refuses, which covers snapshot writes, checkpoint writes and the rolling re-chain.
   The maintenance door refuses at the top of every mutating method (`RewritePayload`, `RewritePayloads`, `ShredStreamKey`,
   `RevokeScopeKey`, `RechainLog`, `TruncateBelow`, `Reclaim`), so a refusal comes before an external revocation or cache
   poisoning. `ArchiveSegment` refuses too, because it writes a file, and an acknowledged plaintext export does not lift
   that. `SqliteTransactionalProjectionPump.RunToHead` refuses before reading a page, so no apply callback runs.

   Read-only and offline operations do not mix. `RekeyAsync` (source or target) and `RestoreFromArchiveAsync` refuse
   read-only options before a key is asked for, a file is touched or the sink is read: both replace database files.

6. **Refused configurations, at factory construction.** `:memory:` (no log to read), `LockingMode.Exclusive` (it would
   block the log's own writer for as long as the reader is open) and a `ReplicationSink` (the pump checkpoints) throw
   `ArgumentException` before any file is touched. Because of the first two, a read-only store never routes reads through
   the writer gate. `ExecuteRead` calls a new private `ExecuteOnWriterConnection` when it does share that connection, so
   synchronization and write authorization stay separate whichever configuration is allowed later.

7. **`StoreOpenFailure.RecoveryRequired`.** A hot rollback journal (SQLITE_READONLY_ROLLBACK) or a WAL index the reader
   cannot rebuild is reported as this typed failure, translated in the factory, instead of the raw "attempt to write a
   readonly database". The remedy is a writable open by the project that owns the log.

## What SQLite actually does (MEASURED)

Measured on Windows against the pinned stack (Microsoft.Data.Sqlite 10.0.8, `SQLite3MC.PCLRaw.bundle` 2.3.3), keyed and unkeyed, with file hashes taken before the open, during it and after the close:

| State of the log and its directory | Result |
| --- | --- |
| WAL, no `-wal`, no `-shm`, directory writable | Reads. SQLite **creates a zero-byte `-wal` and a `-shm` and leaves them** after the close. The database is byte-identical. |
| WAL, non-empty `-wal`, no `-shm`, directory writable | Reads, including the rows only in the `-wal`. `-shm` is built. Database and `-wal` are byte-identical after the close. |
| `-wal` and `-shm` present, directory refuses new files | Reads. `-shm` changes; database and `-wal` are byte-identical. |
| All files read-only and the directory refuses new files, `-wal` and `-shm` present | Reads, and no file changes at all. |
| `-wal` or `-shm` absent, directory refuses new files | `SQLITE_CANTOPEN` (14) at the first page access. Translated to `StoreOpenException` (`CannotOpen`), naming the `-wal`/`-shm` requirement. |
| Rollback-journal log | Reads. No sidecars appear. |
| Hot rollback journal (a crash mid-transaction) | `SQLITE_READONLY_ROLLBACK` (primary 8, extended 776). Translated to `RecoveryRequired`. Nothing is rolled back or deleted. |
| The file does not exist, directory writable | `SQLITE_CANTOPEN`. Nothing is created. |
| Zero-byte file | Opens at `user_version` 0, then `StoreSchemaVersionException`. |
| `file:` URI with `mode=rw` | `SQLITE_PERM` (3). Translated to `StoreOpenException` (`CannotOpen`). |
| `PRAGMA wal_checkpoint`, `journal_mode` or `user_version=N` on a read-only connection | `SQLITE_IOERR` (778, 3850) or `SQLITE_READONLY` (8). No file changes. |
| Last connection closes, with and without `NO_CKPT_ON_CLOSE` | No checkpoint and no removal of the `-wal`, either way. |

**So the spec's "the `-shm` touch is the only file effect" is not quite so.** On a cleanly closed WAL log (no sidecars),
SQLite also creates an empty `-wal`. That file holds no content, and an empty `-wal` is exactly what a next writer expects,
but it is a new file beside the log. The store does not delete it: another process may have opened the log meanwhile and
deleting a `-wal` a writer is using loses committed data.

**`immutable=1` was tested and rejected as the default.** It reads a log in a directory that refuses new files without
touching anything, but SQLite then takes no locks and a writer appearing later produces wrong or torn reads. A consumer
who knows no writer can be live can pass a `file:` URI data source with `immutable=1`. That parameter was measured on a bare
connection, not through the store; a test does show that URI parameters reach SQLite through the factory (`mode=rw` above).

## Consequences

- **Additive, so 0.52.0.** New public members only: `SqliteDatabaseOptions.ReadOnly`, `StoreReadOnlyException`,
  `StoreSchemaVersionException`, `StoreOpenFailure.RecoveryRequired`. The default open is unchanged, except that the
  writable pragmas moved into `ApplyWriterPragmas` with `fullfsync` now set before `memory_security`, which neither depends
  on.
- A read-only store holds one idle read-only connection for its lifetime (the writer connection), which holds no lock
  outside a read and only a shared one in WAL. Like any other connection, it keeps the owner's last close from deleting the
  `-wal`.
- The network-filesystem guard applies to every read-only open, whatever `JournalMode` says: the connection uses the mode
  the file has, and an encrypted file hides that mode until a connection opens. A rollback-journal log on a share therefore
  needs `AllowWalOnNetworkFilesystem = true`.
- `SqliteDatabaseOptions.JournalMode`, `Synchronous` and `FullFsync` are ignored by a read-only connection.

### What is not verified here

- **macOS and Linux.** The measurements are from Windows. `ReadOnlyOpenTests` runs on those systems at push, including the
  directory-refusal test (a `0555` directory), which needs a non-root user: a root user would bypass the mode.
- **`SQLITE_READONLY_RECOVERY` / `SQLITE_READONLY_CANTINIT` (extended 264 and 1288).** The translation covers them by primary
  code; they were not produced here, because the two states that could reach them either worked or reported
  `SQLITE_CANTOPEN` on this Windows stack.

### Measured on macOS

A directory that refuses new files reports `SQLITE_READONLY_DIRECTORY` (extended 1544) on macOS where Windows reports
`SQLITE_CANTOPEN`. Both are `StoreOpenFailure.CannotOpen`: no writer's recovery is pending in that state.
