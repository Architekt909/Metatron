# ADR-0096 - An unencrypted store reads through SQLite's own file layer, and a refused read names its cause

**Status:** Accepted
**Extended by [ADR-0098](0098-a-refused-file-access-carries-its-cause.md) (2026-09-29):** the cause as a value, not only words.
**Date:** 2026-09-28
**Builds on:** ADR-0063 (the SQLite3MultipleCiphers bundle and the ChaCha20 pin), ADR-0035 (encryption at rest fails
closed), ADR-0062 (typed errors instead of raw SQLite ones), ADR-0012 (per-operation read connections), ADR-0028 (the
network-filesystem WAL guard). Ships in 0.49.0, with the same fix for the inspector's own opens.

## Context

SQLite reaches the disk through a "VFS", its file layer. SQLite3MultipleCiphers (the `SQLite3MC.PCLRaw.bundle` 2.3.3
this repository pins) registers its own VFS as the default, wrapping SQLite's operating-system VFS, and decrypts pages
as they pass through it.

**The wrapper drops read errors.** VERIFIED from the v2.3.3 source, `src/sqlite3mc_vfs.c`: `mcIoRead` calls the wrapped
file's read, returns early only for `SQLITE_IOERR_SHORT_READ`, and otherwise overwrites the result with the return of
the per-file-type handler (`mcReadMainDb`, `mcReadWal`, `mcReadMainJournal`, `mcReadSubJournal`), each of which starts
from `SQLITE_OK`. So a read the operating system refused is reported to SQLite as a success, and SQLite uses the page
buffer as it was: zeros, or bytes an earlier page left in that memory. This holds for the database, its write-ahead
log (WAL) and its journals, and on every operating system. Upstream fixed it on 2026-09-16 (commit `b4a88cf`, "Do not
drop read errors of the real file"); no release carries the fix yet (the newest, v2.5.1, is from 2026-08-27).

**What triggers it.**
- Windows: another process locks a byte range of the database file, and Windows refuses reads of that range
  (`ERROR_LOCK_VIOLATION`). Backup, sync and antivirus tools do this. MEASURED (probe, before this change): with bytes
  4096 to the end locked, the default VFS gave `SQLITE_CORRUPT` 25 of 25 times serially and 48 of 48 across 8 threads;
  with the whole file locked, `SQLITE_NOTADB`; the same read through the `win32` VFS gave `SQLITE_IOERR_READ` 6 of 6.
  Under load the inspector once printed rows of another database, which had left its pages in the reused buffer.
- Linux and macOS: file locks are advisory and never refuse a read, but a real read error (for example `EIO` from a
  failing disk or a network share) is dropped the same way. VERIFIED from the source (the wrapper's code is the same on
  every system; SQLite's `unixRead` returns `SQLITE_IOERR_READ` or `SQLITE_IOERR_CORRUPTFS`, which the wrapper
  overwrites); not reproduced, as it needs a failing device.

**What a consumer saw through the library.** MEASURED by the regression tests in this change, run on the code before
it: a plaintext store read through `IEventLog.ReadFrom` with pages past the first locked threw a raw
`SqliteException` "SQLite Error 11: database disk image is malformed"; the same code path can return rows the file does
not hold. A keyed store threw the same raw error. Opening either store with page 1 locked threw
`StoreOpenException` with `NotADatabaseOrWrongKey`, advising a password change for a file that another program held;
in a second run the plaintext open threw a raw "malformed" instead, because the verdict depends on whatever the unfilled
buffer held. With the write-ahead log locked, a plaintext read threw `StoreOpenException` and a keyed read a raw
"disk I/O error" (the keyed WAL path re-reads the frame header, and that second read's error is not dropped).

**Keyed stores already fail closed.** VERIFIED from `src/cipher_chacha20.c` (`DecryptPageChaCha20Cipher`, the
`poly1305_tagcmp` check) and `src/codecext.c` (`sqlite3mcCodec`): every page carries a Poly1305 tag computed with a
one-time key derived from the database key, the page's random nonce and its page number. A buffer the read never
filled holds zeros or a decrypted page (pages are decrypted in place), so the tag check fails; the codec zeroes the
buffer and returns `SQLITE_CORRUPT` (`SQLITE_NOTADB` for page 1). MEASURED: the keyed regression test got
`SQLITE_CORRUPT`, never data. A keyed store cannot leave the wrapper, because the wrapper is what decrypts.

**Mixing the two file layers is safe.** A store that moves to the `win32` or `unix` VFS still shares its file with
connections that use the wrapper: a process on an older Metatron, the inspector, or the consumer's own SQLite code.
VERIFIED from `sqlite3mc_vfs.c`: the wrapper passes `xLock`, `xUnlock`, `xCheckReservedLock`, `xShmMap`, `xShmLock`,
`xShmBarrier`, `xShmUnmap`, `xFetch`, `xUnfetch`, `xFullPathname` and the file-size, sync and truncate calls straight to
the wrapped file, and without a key (`codec == 0`) it reads and writes every page and WAL frame unchanged. So both
layers run the same operating-system locking code on the same bytes, and in one process the same `-shm` mapping:
SQLite's `os_win.c` finds the shared-memory node by the full path name, which `GetFullPathNameW` normalizes the same
way for both. MEASURED by `OsVfsTests`, which asks SQLite for the VFS a connection really runs on
(`SQLITE_FCNTL_VFSNAME`): a store on `win32` and a connection through the wrapper see each other's WAL frames and block
each other's writes, and the wrapper's own name ends in `/win32`. The same tests run at push on Windows and on the
Linux and macOS peers, where they prove the same for `unix`.

**On POSIX, closing a file releases the process's locks on it.** VERIFIED from `os_unix.c` (SQLite 3.53.0, the note
"If you close a file descriptor that points to a file that has locks, all locks on that file that are owned by the
current process are released") and sqlite.org/howtocorrupt.html section 2.2. SQLite's unix VFS survives this only for
its own descriptors: it keeps one record per file for every connection in the process (`unixInodeInfo`) and defers
closing a descriptor while another holds a lock (`unixClose`). A `FileStream` that the library opens and closes on the
database gets no such care. MEASURED (Linux 6.18, WSL2, SQLite 3.45.1): a WAL connection held its read lock on the
SHARED range; after another descriptor on the same file was opened and closed in that process, the lock was gone, and
a second process's connection closed as the last one, checkpointed and deleted the `-wal` that the first connection
was still using. Windows is different: a byte-range lock belongs to the handle that took it, and closing another
handle leaves it in force (MEASURED: a lock on one handle still refused a read after a second handle in the same
process was opened and closed).

**Path shapes.** A keyed store's data source is a SQLite filename URI (the ADR-0063 cipher pin). A UNC path became
`file://server/share/db`, whose `server` SQLite reads as the URI authority, which may only be empty or `localhost`
(sqlite.org/uri.html). MEASURED: a device path (`\\?\C:\...`) failed with "invalid uri authority: %3F", and
`file://localhost/C$/...` failed with `SQLITE_CANTOPEN`, because it names a local path. The URI encoder also escaped a
C1 control character by its code point (one byte after SQLite decodes it, not the character's two UTF-8 bytes) and
turned every backslash into `/`, although on Linux and macOS a backslash is an ordinary character of a file name; both
named another file. The network WAL guard (ADR-0028) took every path that starts with two backslashes for a UNC path,
so a local `\\?\C:\...` store was refused WAL under the default options. And a verbatim path (`\\?\`) hands Windows the
path as written, while SQLite normalises it: MEASURED, `\\?\C:\x\folder.\events.db` opened `C:\x\folder\events.db`,
another file, on either layer.

## Decision

1. **An unencrypted file-backed store opens through SQLite's own operating-system VFS**: `win32` on Windows, `unix` on
   every other system. VERIFIED: `os_win.c` registers `win32` as the default; every build of `os_unix.c` (the file
   layer of every system that is not Windows) registers a VFS named `unix` first and makes it the default unless the
   build names another with `SQLITE_DEFAULT_UNIX_VFS`, so `unix` is what the wrapper wraps, which `OsVfsTests` checks
   at run time on each system. The factory sets Microsoft.Data.Sqlite's `Vfs` connection keyword, which it passes to
   `sqlite3_open_v2` as the VFS argument (VERIFIED in its source), so the data source stays the raw path and no path
   shape needs a URI. A `vfs=` parameter in a consumer's own `file:` URI still wins, as SQLite gives the URI parameter
   precedence (VERIFIED in `main.c`, `sqlite3ParseUri`). Keyed stores and in-memory stores keep the wrapper. The
   offline re-key opens its unkeyed connections the same way, except the one that adds a key to a plaintext copy:
   `PRAGMA rekey` exists only on the wrapper.
2. **A refused file access is an error that names its cause.** Every store read and append catches `SQLITE_IOERR`,
   `SQLITE_CORRUPT` and `SQLITE_NOTADB`. `SQLITE_IOERR` becomes an `IOException` whose message names the file and says
   what failed, worded by the extended result code: a read (a lock or a transient disk error, retry), a write or a
   flush (check the storage before retrying), or another operation. During the open the same failure is a
   `StoreOpenException` with `CannotOpen`; the SQLite error is the inner exception either way.
   **On Windows only**, before any of the three errors stands, the adapter reads the file itself, with the sharing
   SQLite uses: page 1 for `SQLITE_NOTADB`, otherwise the whole file, and the WAL and rollback journal if present. It
   skips SQLite's own 512 lock bytes at offset `0x40000000` (`os.h`), which no page uses and another connection may
   hold. A read the system refuses becomes the `IOException` (or `StoreOpenException`) above, naming the lock, the
   permission or the disk error; a `SQLITE_CORRUPT` or `SQLITE_NOTADB` from a file that reads cleanly keeps SQLite's own
   verdict, and a file that was checked once is not read again for the same failure. The check runs only on the
   failure path, outside the write gate and after the read connection is released. One reader (`FileReadCheck`)
   serves the store and the inspector.
   **On Linux and macOS the store never opens its own database file**, because closing that handle would release the
   locks its connections hold (Context). No lock refuses a read there, so the check could find only what SQLite's own
   layer already reports for an unencrypted store.
   **A `file:` URI data source is never read by the check**: its path would have to be decoded exactly as SQLite
   decodes it, and a wrong decoding would read a different file.
3. **Path shapes.** A path whose URI path starts with `//` goes after an empty authority: `file:` + `//` +
   `//server/share/db`. This covers UNC paths, DOS device paths (`\\?\`, `\\?\UNC\`, `\\.\`) and a POSIX path starting
   with two slashes; every other path keeps the URI it had. The URI encoder escapes `%`, `?`, `#`, a space and every
   control character as their UTF-8 bytes, and turns a backslash into `/` on Windows only. The WAL guard treats a
   verbatim or device path to a drive (`\\?\C:\...`, `\\.\C:\...`) as that drive, so a local one runs WAL by default;
   `\\server\...`, `\\?\UNC\...` and any other device path stay network. A verbatim path whose ordinary spelling Windows
   normalises to another path is refused with an `ArgumentException` that names the file SQLite would open. The
   inspector applies the same encoder, the same verbatim rule and the same VFS name (`WindowsPathSpelling`,
   `SqliteCipherPin`, `SqliteOsVfs`).
4. **The check that encryption engaged reads page 1 through SQLite, not a `FileStream`.** The ADR-0035 guard, which
   runs while the store's writer connection is open, used to read the file's first 16 bytes with its own handle, which
   on Linux and macOS released the writer's lock. It now opens the file through SQLite's own VFS, with no key and
   `immutable=1` (read-only, no locks; SQLite opens an immutable file like a temporary one, `pager.c`
   `act_like_temp_file`, which never opens a WAL, so the probe never touches the store's WAL index). If page 1 reads as
   a SQLite page without a key, the file is plaintext and the guard fails closed as before; SQLite's `unixClose` keeps
   the store's locks in force. A file shorter than the 100-byte header, or a `file:` URI data source, cannot disprove
   encryption, as before.

## Consequences

What a refused read gives the caller, by store and system:

| Store | Windows | Linux and macOS |
| --- | --- | --- |
| Unencrypted | `IOException` (or `StoreOpenException` with `CannotOpen` at open) naming the lock; SQLite's own layer reports the refused read, so no data the read did not receive | A disk error is `SQLITE_IOERR` from SQLite's own layer, reported as the `IOException`; no lock refuses a read |
| Encrypted | The cipher's page authentication turns the refused read into `SQLITE_CORRUPT`/`SQLITE_NOTADB`; the after-the-fact check names the lock while it is still held. A lock released before the check (the win32 layer retries a lock violation for about 1.4 s, `winRetryIoerr`) leaves SQLite's "corrupt" error: retry before restoring from a backup | A disk error still reads as corrupt: the wrapper drops it, and the store does not read the file itself. This stays until the bundle carries upstream commit `b4a88cf` |
| Any, named by a `file:` URI | Not checked: an encrypted store reports a refused read as SQLite does | As the row above |

- MEASURED: the eight lock cases in `LockedFileReadTests` (pages past page 1, page 1, the WAL and the open, each
  plaintext and keyed) fail on the code before this change and pass on it. The four plaintext cases also assert that
  SQLite's own error is `SQLITE_IOERR`, which fails with the routing of (1) removed: SQLite then reports 11 or 26.
  `PosixLockRetentionTests` (Linux) observes the store's SHARED lock from inside the process with an
  open-file-description lock query and shows it survives the failure path and the encryption check.
- **Breaking, so 0.49.0 (a minor bump on the 0.x line).** A read or an append that hits `SQLITE_IOERR` now throws
  `IOException`, not `SqliteException`, and so does a refused read that SQLite reported as corrupt; at open,
  `SQLITE_IOERR` and a refused read are `StoreOpenException` with `CannotOpen` instead of `SqliteException` or
  `NotADatabaseOrWrongKey`. A `catch (SqliteException)` that matched code 10 no longer does. A Windows verbatim path
  that names another file is refused where it used to open that file. No public type is added.
- The `SqliteEventStore` read path also turns a `StoreOpenException` that a read's own connection raises for a refused
  page 1 into the read's `IOException`, so a caller of a read catches one type.
- Cost: none on a successful operation. On Windows, a `SQLITE_CORRUPT` or `SQLITE_IOERR` path reads the whole database
  once. The encryption check opens one extra read-only connection per keyed store open.
- An unkeyed store's connection can no longer key a database it `ATTACH`es or run `PRAGMA key` (for example from
  `OnConnectionOpened`): the connection runs on a VFS without encryption, and SQLite3MultipleCiphers refuses with
  "Setting key failed. Encryption is not supported by the VFS." (VERIFIED, `codecext.c`, `sqlite3_key_v2`). A
  `vfs=multipleciphers-win32` (or `-unix`) parameter on the attached file's URI restores the wrapper; INFERRED from
  `mcFindVfs`, not tested.
- Residual, keyed stores (INFERRED from the source, not reproduced): `mcReadMainDb` returns success for a failed
  16-byte read of the salt at offset 0, which then yields a wrong key and `SQLITE_NOTADB`, which the check in (2)
  names on Windows when the lock is still held; and its partial-page path decrypts the codec's shared page buffer,
  which can still hold the ciphertext of the page this connection last wrote, so a failed partial read of page 1
  could return that page's own earlier content. The fix for both is the upstream commit; take it when a bundle release
  carries it.
- Residual, durable replication on Linux and macOS (not changed here): the pump streams each generation's base from
  the raw `.db` through a `FileStream` it closes afterwards (`OpenBaseSnapshotStream`, ADR-0072), which releases the
  process's locks on the file in the same way. A lock-safe base read needs either a handle the store keeps open for
  its whole life or a read through SQLite's own VFS; either changes ADR-0072's design and is its own decision. The
  `-wal` tail reads are safe: SQLite holds no fcntl lock on the `-wal` itself.
- When a bundle with the upstream fix is pinned, the wrapper reports errors itself. Decision (1) then costs nothing and
  can stay; decision (2) still names the cause, which SQLite alone does not.
