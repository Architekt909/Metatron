# ADR-0098 - A refused file access carries its cause as a value

**Status:** Accepted
**Date:** 2026-09-29
**Extends:** ADR-0096 (a refused read names its cause), which named the cause in the message only.
**Builds on:** ADR-0062 (typed errors instead of raw SQLite ones), ADR-0012 (per-operation read connections). Ships in
Metatron 0.50.0.

## Context

ADR-0096 made a refused file access an error that names its cause: after the store opens, an `IOException` whose
message says "another process has locked part of the file" or "this process is not allowed to read the file"; during
the open, a `StoreOpenException` with `Failure = CannotOpen` and the same words. On Windows the store learns the cause by
opening and reading the file itself, with the sharing SQLite uses (`FileReadCheck`), and classifying the error that
read gets: `ERROR_LOCK_VIOLATION` (33) or `ERROR_SHARING_VIOLATION` (32) in the low 16 bits of the `IOException`'s
`HResult`, or an `UnauthorizedAccessException` for `ERROR_ACCESS_DENIED`.

**The cause was only words.** A consumer that wants to retry on a lock, and only on a lock, had no supported signal:
`CannotOpen` covers a missing directory, a missing permission, a lock and a failed disk alike, and the `IOException`
after open has no property at all. MEASURED in a consumer: its code matched the message text, the text changed, and a
lock silently read as "corrupt". Message text is for people; code needs a value.

**What each system can report.**
- Windows enforces byte-range locks and share modes against other handles, so a lock refuses an open or a read, and the
  refusal carries the reason. The store may open and close its own handle there: a lock belongs to the handle that
  took it (ADR-0096, MEASURED).
- SQLite's `win32` layer does not pass that reason on. VERIFIED from `os_win.c` (SQLite 3.53.0): `winOpen` retries a
  failed `CreateFileW` while `winRetryIoerr` accepts the error (`winIoerrCanRetry1`: `ERROR_ACCESS_DENIED`,
  `ERROR_SHARING_VIOLATION`, `ERROR_LOCK_VIOLATION` and four network and device errors), 10 times with a delay of
  25 ms times the attempt, first read-write and then read-only, and then returns `SQLITE_CANTOPEN` alone. So a file
  another program holds without sharing, and a file this process may not read, both reach the store as the same
  `SQLITE_CANTOPEN`, which ADR-0096 did not classify.
- Linux and macOS: record locks are advisory and never refuse an open or a read (ADR-0096), so there is no lock to
  report. A missing permission does refuse the open, but the store has no evidence of it: SQLite records the `errno`,
  and Microsoft.Data.Sqlite 10.0.8's `SqliteException` does not expose it (VERIFIED: its public properties are
  `SqliteErrorCode`, `SqliteExtendedErrorCode`, `IsTransient`, `SqlState`, `BatchCommand` and those of
  `DbException`). The store cannot open the file itself to look, because closing that descriptor releases every lock
  the process holds on the file (ADR-0096).
- A `file:` URI data source and an in-memory store are never checked (ADR-0096), on any system.

## Decision

1. **A public enum `StoreFileAccessCause` in `Metatron.Sqlite`**, with three members:
   - `NotDetermined` (0): the store has no evidence of the cause. Always the value on Linux and macOS, for an in-memory
     store and for a `file:` URI. On Windows, the value when the store's own open and read succeed by the time it
     looks, and when the operating system's error is neither a lock nor a denied access.
   - `Locked`: Windows only. The store's own open or read got `ERROR_LOCK_VIOLATION` or `ERROR_SHARING_VIOLATION`.
   - `PermissionDenied`: Windows only. The store's own open or read got `ERROR_ACCESS_DENIED`.

   A cause is named only from an error the operating system gave the store's own open or read. Nothing else counts as
   evidence: not SQLite's result code, not the message, not the system the store runs on.
2. **A public sealed `StoreFileAccessException : IOException`**, with `Cause`. Every refused access that ADR-0096 turned
   into an `IOException` after the store opened (a read, an append, the maintenance door, the snapshot and checkpoint
   stores) is now this type, with the same message and the same inner `SqliteException`. That includes the refused
   read of page 1 by a read's own connection, which ADR-0096 converts from the open's `StoreOpenException`; it carries
   the cause the open found.
3. **`StoreOpenException.FileAccessCause`**, a new property, with a new constructor
   `(StoreOpenFailure, StoreFileAccessCause, string, Exception?)`. The existing constructor gives `NotDetermined`.
   `Failure` stays `CannotOpen` for every refused access, exactly as before.
4. **On Windows, `SQLITE_CANTOPEN` at the store's open is checked too.** Before the general "could not be opened" error
   stands, the store opens the database file, its write-ahead log and its rollback journal with SQLite's sharing,
   reads no byte, and closes them. A lock or a denied access becomes a `StoreOpenException` with `CannotOpen`, the
   cause, and the message ADR-0096 already uses for that cause. Any other error of that open (a path Windows rejects,
   too many open files) says no more than SQLite's own, so the general error stands. A missing file refuses nothing.
   A directory is skipped: Windows refuses to open a directory as a file with `ERROR_ACCESS_DENIED` (MEASURED:
   `UnauthorizedAccessException`, `HResult` 0x80070005), which would read as a missing permission. The same skip
   applies to the read check of ADR-0096.

### Why a property and a type, not new `StoreOpenFailure` members

A `StoreOpenFailure.Locked` member would move a lock out of `CannotOpen`. A consumer that handles
`StoreOpenException { Failure: StoreOpenFailure.CannotOpen }` today, as the samples in this repository do, would stop
matching a lock and fall through to its generic handler: a silent change of behaviour in code that still compiles.
A property that refines `CannotOpen` keeps every existing match working and adds the distinction for code that asks
for it.

### Why one exception type with a cause, not a `StoreFileLockedException`

One type per cause would need a sibling type for each cause and a common base for "any refused access". One type with
a cause mirrors `StoreOpenException` and `Failure`, reads the same in a `catch` filter
(`catch (StoreFileAccessException e) when (e.Cause == StoreFileAccessCause.Locked)`), and derives from `IOException`,
so every `catch (IOException)` written against 0.49 still catches it. `Exception.Data` entries and a Windows `HResult`
were rejected: the first is stringly typed and undiscoverable, and the second exists on Windows only and is the same
brittle matching this decision removes.

## Consequences

What a consumer can observe, by system:

| Failure | Windows | Linux and macOS |
| --- | --- | --- |
| Another program has locked a byte range the store reads | `Locked` (`StoreFileAccessException` after open, `StoreOpenException` with `CannotOpen` at open) | Never happens: locks are advisory |
| Another program has the file open without sharing | `Locked` at open (new: was `CannotOpen` with the general message) | Never happens |
| This process may not open the file | `PermissionDenied` at open (new: was `CannotOpen` with the general message), and on a read whose own connection cannot open (`StoreOpenException`, as before) | `CannotOpen`, `NotDetermined` |
| A lock released before the store looked, a disk or network error | `NotDetermined` | `NotDetermined` |
| A missing directory, a directory at the path, a wrong key, a network share | `NotDetermined` | `NotDetermined` |
| Any failure of a `file:` URI or in-memory store | `NotDetermined` | `NotDetermined` |

- **Additive, so 0.50.0 (a minor bump).** Two public types, one constructor and one property are added. No member is
  removed or changed, no `Failure` value changes, and every exception keeps its base type and inner exception, and its
  message wording except for the one Windows open message named below, so existing `catch` clauses and `switch` arms
  behave as before. Two things are observably different: the
  runtime type of the post-open `IOException` is now the derived `StoreFileAccessException` (only code that compares
  `GetType()` with `typeof(IOException)` notices), and on Windows a `CANTOPEN` caused by a lock or a denied access now
  has a message naming that cause instead of the general one.
- New members may be added to `StoreFileAccessCause` later; its documentation says to keep a default arm. An
  exhaustive `switch` expression without one would then warn (CS8509), which a build with warnings as errors turns into
  an error.
- `Locked` is evidence of a lock at the moment the store looked, not a promise that a retry will succeed. A lock
  released in between gives `NotDetermined`. `PermissionDenied` is Windows' `ERROR_ACCESS_DENIED`, which Windows also
  returns for a file another program is deleting (INFERRED, not tested).
- Cost: none on a successful operation. On Windows, a `SQLITE_CANTOPEN` at open costs up to three more file opens,
  after SQLite's own retries.
- Not changed: a read whose own connection meets `SQLITE_CANTOPEN` still throws `StoreOpenException` (now with the
  cause), because turning it into `StoreFileAccessException` would break a `catch (StoreOpenException)` around reads.
  The offline re-key's own open and the replication base reader (`DatabaseFileStream`, ADR-0097) report as before,
  without a cause.
- MEASURED on Windows: `LockedFileReadTests` (a locked page, page 1 and the write-ahead log on read, the write-ahead
  log on append, a locked page 1 at open, a file held without sharing at open, each plaintext and keyed) assert
  `Locked`; `StoreFileAccessCauseTests` asserts `PermissionDenied` for a file whose access control denies this account
  its data, at open and on a read; it and `StoreOpenExceptionTests` assert `NotDetermined` for a missing directory, a
  directory at the path, a wrong key, a file that is not a database, and `SQLITE_CORRUPT` stays a `SqliteException`
  for real damage in a file that reads cleanly. The Linux and macOS arm (a file with no permissions opens as
  `CannotOpen` with `NotDetermined`) runs at push on the peers.
