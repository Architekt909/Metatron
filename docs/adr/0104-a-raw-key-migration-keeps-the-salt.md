# ADR-0104 - A raw-key migration keeps the file's salt

**Status:** Accepted · **Superseded in part by [ADR-0117](0117-replication-reads-the-files-sqlite-names-and-a-re-key-replaces-the-file-a-link-leads-to.md)** (a link at the end of the path is resolved by `DatabaseFileLocation`, realpath(3) on Linux and macOS)
**Date:** 2026-11-10
**Amends:** ADR-0102 (decision 6's re-key call and its crash claim). Ships in Metatron 0.54.2.

## Context

ADR-0102 promised that a crash at any moment of `MigrateToRawKeyAsync` leaves a complete log under exactly one of the two keys.
[internal project] found that a process killed late in the re-key leaves a store that neither key opens: 17 of 24 aimed kills on a 108 MB
store on Windows, and the same state on Linux. Removing the `-journal` alone made every such store open under the raw key.

ADR-0102's own kill test used delays of 2 to 500 ms on a 146 MB log, which never reached the end of the re-key.

The cause, measured on the pinned stack (SQLite3MC.PCLRaw.bundle 2.3.3):

- A password-keyed file holds its key-derivation salt in the clear, in the first 16 bytes.
- `sqlite3_rekey_v2` with the framing `raw:` + 32 key bytes writes a new random salt. Page 1 reaches the file at the commit.
- So between page 1 reaching the file and the journal's deletion, the password derives a wrong key from the new salt. The raw key
  must roll back a journal of old-key pages, which it cannot read. Neither key opens the store.

## Decision

1. **The re-key keeps the salt.** The migration asks for the 16 salt bytes with `PRAGMA cipher_salt` on its own connection, then calls
   `sqlite3_rekey_v2` with `raw:` + 32 key bytes + those 16 bytes. It does not read the file directly: on Linux and macOS, opening a
   second descriptor on the file and closing it cancels the process's POSIX locks, the exclusive lock included (ADR-0096).
   SQLite3MultipleCiphers then leaves the salt as it was. The old
   key stays derivable until the commit, so SQLite's rollback journal holds ADR-0102's promise without extra work. The result still
   opens under the ordinary `raw:` + 32 key bytes framing: a raw key is not derived, so the salt does not change what it opens.
   Keeping the salt reuses no key stream, because the cipher's nonce is per page and random. The buffer holding this framing is pinned
   and zeroed on every exit.

2. **A re-run repairs a store that 0.53.0 to 0.54.1 damaged.** With the same arguments, when neither key opens the file and a
   non-empty `-journal` exists, the migration copies the file without the journal and proves the copy under the new key: `quick_check`
   reads every page and checks its authentication tag, and a digest reads every row of every table. Only then does it delete
   the journal. The copy is overwritten on each attempt, so a copy from a killed repair is never read as proof. The result is
   `Performed = false`.

   If the proof fails, the store and the journal stay byte for byte as they were, and the caller gets
   `LedgerRekeyAbortedException(SourceUnopenable)` saying not to delete the journal. That covers a wrong key and a page that does
   not authenticate. A file operation that fails during the repair is reported the same way, and a retry starts over.

   A lock file held exclusively from before the journal check until the journal is deleted stops two repairs overlapping. No writer
   can be active, because no key opens the store while the journal is there. On Linux and macOS the repair resolves a symbolic link at
   the end of the path first, because SQLite names the journal after the link's target.

3. **A busy file is not a wrong key.** The new-key probe used to treat every SQLite error as "the new key does not open it". It now
   raises `StoreBusyException` for a busy or locked file, so contention can never lead to a repair.

The alternative was to leave the salt alone and only repair after a crash. That leaves a window where no key opens the store,
which breaks the promise for a consumer that does not retry. Fixing the framing removes the window.

## Measurements

MEASURED on the development PC (Windows 11, NVMe, .NET 10 Release):

- A re-key with `raw:` + key replaced the first 16 bytes of the file. With `raw:` + key + salt the 16 bytes were unchanged, and in
  both cases the file opened under plain `raw:` + key and refused the old password after the commit.
- With the fix, 24 kills aimed at journal length greater than or equal to file length on a 108 MB store: all 24 landed before the
  commit, every store opened under exactly one key with every event and a valid chain, and a retry finished each one.

## What this does not verify

- Only a process kill was tested. A power loss was not, as in ADR-0102. A power loss after page 1 reaches the disk now rolls back under
  the old key by the same mechanism, since the salt no longer changes, but that was not run.
- The 24-kill figure is from one Windows PC. The test that aims at the same window runs on Windows and macOS in the suite, and a
  smaller log than [internal project]'s.
- A kill during a repair was reasoned about, not run: the store and journal are unchanged until the single delete of the journal.

## Consequences

- A store migrated from a password keeps that password's salt bytes in page 1. They are not secret and nothing reads them under a
  raw key.
- Consumers that still hold a damaged store repair it by running the migration again with the same arguments, on 0.54.2 or later.
- The kill test now aims at the end of the re-key by reading the files (page 1 changing, which happens only at the commit), not by delay,
  and covers a kill as the journal first appears.
