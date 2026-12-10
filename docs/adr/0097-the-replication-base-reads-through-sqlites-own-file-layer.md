# ADR-0097 - The replication base reads through SQLite's own file layer

**Status:** Accepted · **Superseded in part by [ADR-0117](0117-replication-reads-the-files-sqlite-names-and-a-re-key-replaces-the-file-a-link-leads-to.md)** (the `-wal` tail reads the file name SQLite reports for the open writer connection)
**Date:** 2026-09-28
**Supersedes in part:** ADR-0072 (how the raw `.db` bytes are read: the `FileStream` the store opened and closed)
**Builds on:** ADR-0072 (streamed raw-`.db` base snapshot), ADR-0096 (POSIX lock loss, the OS file layer), ADR-0029
(durable physical replication), ADR-0063 (the SQLite3MultipleCiphers bundle and the ChaCha20 pin). Ships in Metatron
0.49.1.

## Context

ADR-0072 streams each replication generation's base from the raw `.db` bytes, off the write gate, while a read
transaction on a second connection pins the WAL snapshot. It read those bytes through a `FileStream` that the store
opened on the database file and closed when the base had shipped.

**On Linux and macOS that close released every lock the process held on the file.** VERIFIED from `os_unix.c` (SQLite
3.53.0, the note above `unixClose` and ADR-0096's context): POSIX record locks belong to the process and the file, and
closing any descriptor of the file drops all of them. That includes the pin's read lock, the writer's SHARED lock and
every other connection's. SQLite's unix layer survives this only for its own descriptors: it keeps one record per file
for all its connections in the process (`unixInodeInfo`) and, while any of them holds a lock, parks a closing
descriptor on that record instead of closing it (`unixClose` calls `setPendingFd` when `pInode->nLock` is not zero;
`posixUnlock` closes the parked descriptors when the count reaches zero). A descriptor the store opened itself gets no
such care.

With the lock gone, another process's connection that closes can believe it is the last one: it takes an EXCLUSIVE
lock on the database file, checkpoints and deletes the `-wal` (`wal.c`, `sqlite3WalClose`) that this store is still
writing. MEASURED: the new `PosixLockRetentionTests` case, run on the code before this change under WSL2 (Linux),
failed for an encrypted and an unencrypted store with "Expected SharedLockHeld(observer) to be True because shipping the
replication base must leave the store's SHARED lock in force ... but found False." ADR-0096 had measured the deletion
itself with a second process. Windows is not affected: a byte-range lock belongs to the handle that took it.

**The `-wal` reads are safe.** VERIFIED from `wal.c`: every WAL lock is taken on the `-shm` index through the database
file's object (`sqlite3OsShmLock(pWal->pDbFd, ...)`), and the only file lock in `wal.c` is the EXCLUSIVE lock on the
database file (`sqlite3OsLock(pWal->pDbFd, ...)`). Nothing locks the `-wal` file, so closing a descriptor of it
releases nothing. `ReadWalTailSingleOpen` stays as it is.

**The constraint (ADR-0072, unchanged):** the base must be the raw on-disk bytes, so it keeps the source's ChaCha20 salt
(the first 16 bytes of an encrypted file) and the `-wal` frames shipped after it decrypt against it on restore.

## Options

1. **The `sqlite_dbpage` virtual table.** Rejected. VERIFIED from `dbpage.c`: it returns pages from the pager
   (`sqlite3PagerGet`, `sqlite3PagerGetData`), that is, the newest version in the WAL, decrypted by the codec on a keyed
   connection. That is a logical image, not the file's bytes, and the salt is not in it. On an unkeyed connection to an
   encrypted file, SQLite cannot prepare a statement at all: loading the schema reads page 1, which is not a SQLite page
   (`SQLITE_NOTADB`).
2. **A descriptor opened once and held for the store's life.** Rejected. It moves the close to the store's dispose, but
   that close still releases the locks of every other connection the process has on the file: a second store on the
   same path, the inspector in the same process, or the consumer's own connection. It is also correct only if every
   store connection has closed first, pool included, which the adapter cannot promise on every dispose path.
3. **Read through SQLite's own file object.** Chosen. Open a second connection on SQLite's OS file layer (`unix`, or
   `win32` on Windows: `SqliteOsVfs.Name`, ADR-0096), read-only, unkeyed, and never run a statement on it. Take its
   `sqlite3_file` with `SQLITE_FCNTL_FILE_POINTER` and read the bytes with that file's own `xRead`. SQLite opened the
   descriptor and SQLite closes it, through `unixClose`, which parks it while any connection in the process holds a
   lock. Every connection of the store uses the same `unix` layer (an encrypted store through the SQLite3MultipleCiphers
   wrapper, which passes locking and closing to it: ADR-0096), so all of them share one `unixInodeInfo`.

## Decision

The base snapshot reads the raw `.db` through `DatabaseFileStream`, a read-only, seekable `Stream` over SQLite's own
file object:

- **It opens** the store's plain database path (a replicating store refuses a `file:` URI; see Consequences) with
  `sqlite3_open_v2(READONLY)` on `SqliteOsVfs.Name`, with no key.
  Opening reads only the 100-byte header, without a lock (VERIFIED: `btree.c`, `sqlite3BtreeOpen`, calls
  `sqlite3PagerReadFileheader`, a plain `sqlite3OsRead`). The pager opens the file at `sqlite3_open_v2` time
  (`pager.c`, `sqlite3PagerOpen`), so the file object exists before any statement. SQLite3MultipleCiphers' per-connection
  hook only registers SQL functions (VERIFIED, `sqlite3mc.c`, `mcRegisterCodecExtensions`), so no key or cipher applies.
- **It takes the file object** with `sqlite3_file_control(db, "main", SQLITE_FCNTL_FILE_POINTER, &file)`, which SQLite
  answers itself, on any VFS (VERIFIED, `main.c`). SQLitePCLRaw 3.0.2 does not expose `sqlite3_file_control`, so
  `SqliteFilePointer` resolves that export from the native library the provider reports (`raw.GetNativeLibraryName()`)
  with `NativeLibrary`. It first proves the module is the provider's: `sqlite3_libversion` returns the address of the
  library's own `sqlite3_version` array (`main.c`), and the address from the resolved module must equal the one the
  provider returns. Another copy of SQLite would mean memory corruption and a separate lock table, so a mismatch is an
  `InvalidOperationException` that says so, never a call.
- **It reads** with `xRead` and sizes the file with `xFileSize`, through the public `sqlite3_io_methods` table
  (`sqlite.h`, the VFS interface; its layout is fixed, and later versions only add members at the end). The OS layer
  has no codec, so the bytes are the file as it lies on disk: an encrypted store's ciphertext with its salt.
  `SQLITE_IOERR_SHORT_READ` (the file became shorter than its length at open; `unixRead` and `winRead` zero-fill the
  rest) and any other error become an `IOException` that names the file, so a changed file is an error, never a torn
  base. Each read holds a reference on the connection's `SafeHandle`, so a dispose racing a read cannot free the file
  under it.
- **It closes** with `sqlite3_close_v2`. On Linux and macOS, `unixClose` parks the descriptor while the pin or any other
  connection holds a lock; SQLite reuses a parked descriptor for the next open of the same file with the same access
  (`findReusableFd`), so repeated bases do not accumulate descriptors.

The pin, the off-gate read, the Exclusive-profile path and the load-bearing salt invariant of ADR-0072 are unchanged.
One mechanism serves every operating system, so the Windows gate and the Linux and macOS peers run the same code path.

## Consequences

- MEASURED: `PosixLockRetentionTests.Shipping_a_replication_base_leaves_the_stores_lock_on_the_file_in_force` (Linux,
  encrypted and unencrypted) fails on the code before this change and passes on it; it then restores every event from
  the replica. `DatabaseFileStreamTests` pins the reader on every system: the bytes equal the file on disk (an encrypted
  file's first 16 bytes are not the SQLite magic), and a missing or shrinking file is an `IOException`.
  `StreamedReplicationTests` (keyed restore of a base shipped under concurrent appends, the chunked stream, the
  checkpoint refused while the base is pinned) pass unchanged.
- ADR-0072's properties hold. No freeze: the read is still off the write gate. No Large Object Heap buffer: the stream
  allocates nothing, and the sink copies in its own bounded chunks. No torn base: the pin, plus a fixed length that a
  shrinking file cannot silently satisfy.
- Trade: reads are synchronous (`ReadAsync` completes on the caller's thread). Each is one positioned read of the
  sink's buffer from a local file; the old `FileStream` was asynchronous only on Windows. The pump's own loop is what
  waits, never an append.
- Trade: the adapter now calls three SQLite functions through native pointers (`sqlite3_file_control`, `xRead`,
  `xFileSize`), with the unsafe code the adapter already allows. The surface is SQLite's public, versioned VFS
  interface, and a module mismatch fails closed before any call.
- A `file:` URI data source is refused for replication, restore and re-key, each with an `ArgumentException` that
  says to give the plain path. The `-wal` tail (ADR-0071), the restore and the re-key reach the files by name, and a URI
  read as a path names another file or none. MEASURED before the refusal (Windows, keyed and unkeyed): the reader
  opened the URI and the base shipped; the tail found no `-wal`, and the pump reported all 20 events durable while
  the replica held the base alone. Dropping the reader's `SQLITE_OPEN_URI` alone would not have stopped it: the
  bundled SQLite is built with `SQLITE_USE_URI` and reads a `file:` name as a URI without the flag (MEASURED,
  `sqlite3_compileoption_used` and an open that reached the decoded path). Before this change the old `FileStream` failed on the URI and the
  pump reported a fault, so the combination never worked. The reader now takes the plain path and passes no
  `SQLITE_OPEN_URI`; the factory's refusal is what keeps a URI out. `ReplicationDataSourceTests` holds all three
  refusals, and shows that a store without a sink still opens a URI.
- Not changed, found here: on Windows, in the Exclusive locking profile, the writer's lock on SQLite's lock bytes at
  offset `0x40000000` (`os.h`) refuses another handle's read of those bytes, so a base read of a database larger than
  1 GiB fails there (the pump retries and then reports the fault). INFERRED from `os_win.c` (`winLock` takes the SHARED
  range exclusively; `winRead` retries a lock violation, then fails), not reproduced. The old `FileStream` had the same
  limit. A fix would read zeros for those 512 bytes, which no page uses.
