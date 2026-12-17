# ADR-0136: a password open that meets another creator's salt opens once more

**Status:** Accepted
**Date:** 2026-12-17
**Builds on:** [ADR-0063](0063-encryption-provider-migration-and-cipher-pin.md) (the cipher),
[ADR-0102](0102-a-raw-file-key-and-its-in-place-migration.md) (the raw key, which needs no salt)

## Context

A password is not the page key. SQLite3MultipleCiphers derives the key from the password and a random 16-byte salt,
and keeps the salt in the first 16 bytes of the file. It reads the salt once, when the connection is keyed. On an
empty file there is no salt to read, so each connection gets a random one of its own.

When several processes open the same new store at once, each is keyed with its own salt. The first to write page 1
puts its salt in the file. The others then hold keys that cannot read page 1, and SQLite reports `SQLITE_NOTADB`,
the same answer a wrong password gets. Metatron told the caller that a correct password was wrong.

Measured against 0.63.3 on Windows and macOS, with 12 processes opening one new store, five times on each system: 55
of 60 first opens failed on each system, and every one succeeded on one more open. Stores with a raw key, with no key,
and with one salt fixed for every opener had no failure in the same runs. Every acknowledged append was stored.

## Decision

1. **A password-keyed open that fails as a wrong key or a foreign file releases its connection and opens once more.**
   The second open reads the salt that is now in the file. A second such failure is reported. On Windows the check of
   a locked file comes first (ADR-0096), so a locked file is reported as locked and is not opened again.
2. **The event store does the same when its migrations meet `SQLITE_NOTADB`.** The open and the migrations share the
   one re-open. In a rollback journal mode an open writes no page,
   so the file can still be empty when the open returns.
3. **A raw key, an unkeyed store and an in-memory store open once.** None of them derives a key from the file.

## Why

- The salt is fixed when page 1 is committed, so one more open is enough. There is no loop and no wait.
- A wrong password costs one more key derivation, measured at about 18 ms on the PC.
- A lock file around creation would be a second lock beside SQLite's own, with its own failures.
- One fixed salt for every store would weaken the key derivation, and a salt of our own would change how a store is made.

## Consequences

- Several processes can open one new password store at the same moment, and each of them gets a working store.
- The stored format, the cipher and the order of writes are unchanged.
- A caller that opens a connection itself in a rollback journal mode and runs its own migrations can still meet
  `SQLITE_NOTADB` on a new file, and opens again to recover.
