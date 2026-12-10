# ADR-0102 - A raw file key and its in-place migration

**Status:** Accepted · Amended by ADR-0104 (the re-key keeps the salt; the end of the re-key did not hold the crash claim below)
**Date:** 2026-11-09
**Builds on:** ADR-0001 (the log is the source of truth; keys never enter it), ADR-0007 (the substrate lifecycle), ADR-0035
(fail-closed encryption at rest), ADR-0038 (zero key material on dispose), ADR-0063 (the pinned cipher), ADR-0075 (the faithful
ledger re-key). Ships in Metatron 0.53.0.

## Context

A consumer that runs one short process per event ([internal project]'s hooks) pays the whole open cost every time. The `Password`
keyword makes SQLite3MultipleCiphers run PBKDF2 on every connection open. That derivation protects a human passphrase. The
consumer's key is not a passphrase: it is 32 random bytes from a key provider, encoded as hex and then stretched for no
gain. On this PC it costs about 18 of the 23 milliseconds of an open, append and close.

So a store needs a way to take a key as it is. A log that already exists needs a way across that loses nothing: its events,
its chain and its replay must come out identical, a crash at any moment must leave it under one of the two keys, and a
writer that does not know about the migration must not lose an acknowledged append.

## Decision

1. **An explicit option, `SqliteDatabaseOptions.RawKey`, not a reading of `Password`.** The engineering call is a typed
   `ReadOnlyMemory<byte>?` beside `Password`. A store that treated a 64-character password as a raw key would stop opening
   every existing log, because `SqliteDatabaseKey.GetExistingPassword` returns exactly that shape of string. Raw mode is
   therefore something the caller says, and bytes stay bytes with no text conversion. A key of any length but 32, or a
   `RawKey` with a non-empty `Password`, is refused with an `ArgumentException` in the factory's constructor, before any file
   is touched. The message states only lengths.

2. **The key reaches SQLite through the native call, and nowhere else.** The factory calls
   `sqlite3_key_v2(db, "main", "raw:" + 32 bytes)` straight after `Open`. No connection string, `PRAGMA` or SQL text ever
   holds it, so a trace, a connection-string log or an exception has nothing to quote. The framing was checked by running it
   on the pinned stack (SQLite 3.53.0, SQLite3MultipleCiphers via `SQLite3MC.PCLRaw.bundle` 2.3.3, see Measurements), not read
   from a document. Binary keys holding NUL and high bytes work. A wrong raw key is `SQLITE_NOTADB`, reported as
   `StoreOpenException` with `StoreOpenFailure.NotADatabaseOrWrongKey`, as a wrong password is.

3. **A raw key is a keyed store in every other respect.** It gets the pinned ChaCha20 cipher, the encrypting file layer, and
   the page-1 proof that encryption engaged (ADR-0035). The archive guard and the other checks that ask "is this store
   encrypted" read the same setting.

4. **A raw-key store never pools connections, whatever `Pooling` says.** The Microsoft.Data.Sqlite pool is keyed by the
   connection string, and the connection string deliberately has no key in it. A pooled connection would serve a caller who
   holds a different raw key. Every connection therefore opens and keys itself, which is cheap now that no derivation runs.
   The cost is on repeated reads from a long-lived store; see Measurements.

5. **Zeroing follows ADR-0038.** The factory holds its own pinned copy of the key, so the garbage collector cannot leave moved
   copies behind. Stores built on a factory are counted, and the copy is zeroed when the last one closes or fails to open.
   Releasing the last hold and zeroing are one step against a new hold, so a store can never start on a key about to be wiped.
   A zeroed factory refuses to open or take a new store with an `ObjectDisposedException` saying so, rather than reporting a wrong key. A factory
   used without a store is zeroed by `SqliteConnectionFactory.ZeroRawKey()`. The caller's own array stays the caller's. The
   migration copies both keys and zeroes both in a `finally`.

6. **The migration is `SqliteEventStore.MigrateToRawKeyAsync(source, rawKey)`, rewriting the file in place under SQLite's
   exclusive lock.** It changes the file key and nothing else: it decodes no payload, re-chains nothing and re-wraps nothing.
   The steps, on one connection:

   - Set `locking_mode=EXCLUSIVE`, then read the journal mode, which is the first page access and takes the lock.
   - Set `journal_mode=DELETE`. On a write-ahead-log (WAL) file this moves every committed frame into the database and removes
     the `-wal` and `-shm`. SQLite3MultipleCiphers refuses a re-key in WAL ("Rekeying is not supported in WAL journal mode.").
   - Hash every table, the schema and `user_version`.
   - Set `synchronous=EXTRA` and call `sqlite3_rekey_v2`. SQLite writes the new pages under a rollback journal, so its commit
     decides which key the file has.
   - Reopen under the new key on a fresh connection, hash again, compare, run `quick_check`, and restore the journal mode.

   The copy-and-rename of ADR-0075 was rejected here for two reasons. Between its last copy and its rename a writer that knows
   nothing about the migration can commit, and the rename then discards an acknowledged append. And a stale old-key `-wal` can
   end up paired with the new-key database, which opens under neither key. Holding the lock every SQLite writer respects closes
   the first gap, and converting out of WAL first removes the second. A live writer or reader makes the journal switch fail
   busy; the caller gets `StoreBusyException` after `BusyTimeoutMs` (plus up to a second of driver retry), with nothing changed.

   A second run on a migrated log is a no-op with `Performed = false`. A file that opens under neither the supplied current key
   nor the new key is `LedgerRekeyAbortedException(SourceUnopenable)`, with nothing changed. A source that is read-only, in memory,
   a URI, missing, without a current key, or configured with a `ReplicationSink` is refused before any file is opened. So is a
   Windows verbatim path that SQLite would open as a different file: the check is the factory's own (ADR-0096), because the
   migration would otherwise re-key a log the caller did not name.

7. **`RekeyAsync` refuses a raw key on either side.** It is the all-layer rotation, built on passwords, and the
   `MigrateToRawKeyAsync` call is the door for a file key. A raw key can be rotated to another raw key with that same call.

## Part 2: the append-cost levers

Each lever was measured against the base build before anything was built. The durability defaults did not change.

| Lever | Verdict | Why |
| --- | --- | --- |
| Create the schema in one transaction on a new log | **Built, on by default** | One commit in place of thirteen, about 11 ms off a new log, with the same durability. A failure rolls the whole schema back to version 0. It applies only when the version read under the write lock is 0, so an existing log still migrates one step at a time, and the public `SqliteMigrator` is unchanged. |
| Lower the commit flush (`synchronous=NORMAL`) | **Rejected, not built** | No gain in total: 23.8 and 22.6 ms against 23.4 and 23.4. The append saves about 1 ms and the close spends it again on the checkpoint's flush. It would also weaken power-loss durability. A consumer that wants it already has `SqliteDatabaseOptions.Synchronous`. |
| Skip the checkpoint on the last close (`SQLITE_DBCONFIG_NO_CKPT_ON_CLOSE`) | **Rejected, not built** | Small and worse in the tail: 22.6 and 22.2 ms against 23.4 and 23.4, with p90 at 31.3 and 33.1 against 30.9 and 29.7. The close saves 1.5 ms and the append 1.4 ms, and the next open is 2 ms slower. A consumer can still set it through `OnConnectionOpened`. No checkpoint option was added, so nothing here can reach a store with a `ReplicationSink`. |

## Measurements

MEASURED on the development PC: Windows 11, AMD Ryzen 9 9955HX3D, Samsung NVMe, .NET 10 Release, default durability
(`synchronous=FULL`) on every row unless the row says otherwise. "Base" is commit 8d57b23 (0.52.0). Each in-process figure is
the median of an open, one append and a close in a running process: 150 samples for an existing log, 50 for a new one, over
three rounds.

| Log | Base, password | New build, password | New build, raw key |
| --- | --- | --- | --- |
| Existing: whole operation (ms, three rounds) | 23.11, 22.90, 22.85 | 23.18, 22.97, 23.08 | **5.53, 5.41, 5.47** |
| Existing: constructor alone (ms) | about 18.4 | about 18.5 | about 1.06 |
| New: whole operation (ms, three rounds) | 40.41, 40.66, 40.46 | **29.94, 29.54, 29.69** | **11.87, 12.54, 12.15** |
| New: constructor alone (ms) | about 37.7 | about 26.8 | about 9.3 |

A consumer pays process start too. Each figure below is the median of 20 whole `dotnet` processes, two rounds.

| Log | Base, password | New build, password | New build, raw key |
| --- | --- | --- | --- |
| Existing (ms) | 113.1, 111.3 | not measured | 92.5, 92.9 |
| New (ms) | 131.0, 128.3 | 117.9, 119.4 | 99.5, 97.1 |

The saving is about 19 ms a process on an existing log, and the rest is the .NET runtime starting.

The cost of decision 4, on a long-lived store reading all 1000 events (`ReadFrom(0)`, 200 samples): pooled password 1.38 ms,
unpooled raw key 2.54 ms. A consumer with a long-lived store that reads constantly should weigh this against the open saving.

Facts checked by running them on the pinned stack:

- Opening and first read of a keyed file, median: password 19.07 ms, raw key 1.23 ms.
- `sqlite3_rekey_v2` is refused in WAL mode and works in DELETE mode.
- `PRAGMA journal_mode=DELETE` with an idle WAL connection holding the file fails with `SQLITE_BUSY` after the bounded wait.
- A process killed during the re-key of a 146 MB log, after delays of 2 to 500 ms, 12 runs: a hot journal was left every time.
  Opening under the new key first gave `SQLITE_NOTADB` and left the journal in place; the old key then recovered all 150000 events.
  The file was always complete under exactly one key.

## What this does not verify

- Only a process kill was tested. A power loss was not. `synchronous=EXTRA` is what SQLite documents for syncing the rollback
  journal's directory, and the migration relies on that documented behaviour.
- The numbers are from one Windows PC. macOS and Linux were not measured.
- The window between the migration's connection closing and its verifying connection locking is not covered by the lock. A writer
  that already holds the new key could change the file there. The only result is a false verification alarm: the rekey has already
  committed, and the message says the log is now under the raw key.

## Findings left as they are

- `RekeyAsync` (ADR-0075) has the two weaknesses that decision 6 rejects: it does not exclude ordinary appenders while it copies,
  and it replaces the file and then deletes the `-wal`. Its contract tells the operator to stop writers. That is unchanged here.
- SQLite3MultipleCiphers treats a `Password` that starts with `raw:` as raw key material. That is existing vendor behaviour, and a
  caller could reach it before this ADR. A key from `GetExistingPassword` is hex and cannot start with it.

## Consequences

- An existing log must be migrated once before it opens with a raw key: a file keyed with a password does not open under the same
  bytes given raw, on purpose.
- The `metatron` inspector has no raw-key flag, so it cannot open a raw-key store. It can be added when an operator needs it.
- Shipped generations of a replicated log stay under their old key. That is why the migration refuses a `ReplicationSink`.
- [internal project] bumps its `Metatron*` pin to 0.53.0 and migrates. Other consumers need no change, and a new log created with a password
  gets the faster schema creation without asking for it.
