# ADR-0035 - Metatron: fail-closed encryption at rest (no silent plaintext file)

**Status:** Accepted
**Date:** 2026-06-16
**Builds on:** ADR-0001 (the encrypted SQLite substrate - the `Password` keyword feeds e_sqlite3mc's
page-level encryption) and ADR-0007 (substrate lifecycle / `SqliteConnectionFactory`). Companion to the
release-hardening security pass (cross-model audit finding **B-07**); related honesty fixes M-09 (README
two-layer framing) and M-05 (proving the cipher actually engaged).

## Context
Metatron is headlined "encrypted at rest." But encryption was **opt-in and failed OPEN**: a consumer who
constructed `SqliteDatabaseOptions` for a real file and simply omitted `Password` got a **plaintext** ledger
on disk - every event payload, stream id, kind, and timestamp readable by anyone with the file - while
believing the branding. Nothing warned them. The cross-model audit flagged this as a fail-open security
footgun (B-07): the dangerous outcome (plaintext) is the *default* outcome, and it is silent.

The fix must not, however, break the legitimate unencrypted cases: an in-memory store has nothing at rest to
protect, and a consumer with non-sensitive, rebuildable, or throwaway data may deliberately want a plaintext
file (e.g. a local cache, a sample, a test fixture). The owner's decision was explicit: **require an
opt-in**, do not redesign the key model.

## Decision
1. **New `SqliteDatabaseOptions.AllowUnencryptedAtRest` (bool, default `false`).** It is the consumer's
   explicit acknowledgement that a **plaintext file on disk is intended**.
2. **A file-backed store with no `Password` and `AllowUnencryptedAtRest = false` fails closed at
   construction.** `SqliteConnectionFactory`'s constructor throws a typed, actionable
   `InvalidOperationException` that names the file, states the risk (every payload written in plaintext while
   Metatron is documented as encrypted), and names the exact remedy - supply `Password` (or a key provider)
   to encrypt, **or** set `AllowUnencryptedAtRest = true` to accept plaintext. The guard runs **first** in the
   constructor, before any connection is opened, so a refusal never touches the disk.
3. **`:memory:` is exempt.** An in-memory database never persists, so there is nothing at rest to expose. The
   exemption recognizes the canonical `:memory:` sentinel and the documented shared/named in-memory URI forms
   (`file::memory:`, `:memory:?cache=shared`) that Microsoft.Data.Sqlite also maps to an in-memory backing.
   The match is **conservative and anchored** - anything not a known in-memory form is treated as a real file,
   so an unusual path can never slip past the guard as "in-memory" (a directory literally named `memory` is
   still guarded).

   > **Corrected 2026-09-27 - see ADR-0092.** `:memory:?cache=shared` is not an in-memory form: SQLite opens it as a
   > file on disk, and so it now goes through the guard. The exempt forms are exactly `:memory:` and `file::memory:`
   > with an optional `?query`, matched as SQLite matches them.
4. **An empty-string `Password` is treated as no password.** e_sqlite3mc keys nothing for an empty string, so
   `Password = ""` is refused the same as `null` - otherwise empty would be a silent fail-open bypass.

5. **Prove encryption actually engaged (the M-05 companion).** Supplying a `Password` is necessary but not
   sufficient: a SQLitePCLRaw bundle that is NOT the encryption-capable `e_sqlite3mc` build silently IGNORES
   `PRAGMA key` and writes a **plaintext** file, so the "whole DB is encrypted" guarantee would be silently
   false. After the schema migrations materialize page 1, the store reads the main database file's first 16
   bytes (`FileShare.ReadWrite`, because the writer connection still holds the file open) and **fails closed**
   if a `Password` was configured yet the header is the cleartext SQLite magic (`SQLite format 3\0`) - i.e.
   encryption did not engage. The message names the file and the cause (a non-mc provider won registration).
   The probe uses the **file magic**, not a PRAGMA: verified empirically against the pinned bundle that
   `PRAGMA cipher` reports the configured cipher name for an *unkeyed* connection too and `PRAGMA
   cipher_version` returns no row, so neither distinguishes "key actually engaged" - but a keyed mc database's
   on-disk header is ciphertext while a plaintext database's is the magic. The check is a no-op when no
   `Password` is configured (nothing claimed) or for `:memory:` (no file), and it never false-refuses: any
   failure to read the header is treated as "cannot disprove encryption", so the guard fires only on a definite
   plaintext header.

This is a **behavioral break on the 0.x line** (a previously-succeeding open now throws), accepted because the
previous behavior was the fail-open security defect being closed, and the remedy is a single explicit flag.

## Invariants / consequences kept by the tests
- **No silent plaintext file is ever created.** File + no password + no opt-in throws *before* the file is
  opened, and the database file is verified absent after the refusal.
- **The opt-in is the only escape, and it works**: file + no password + `AllowUnencryptedAtRest = true` opens
  and round-trips.
- **Encryption still satisfies the guard without the flag**: file + `Password` opens with the opt-in left at
  its safe default.
- **`:memory:` is unaffected** in every form, and a real path whose name merely contains `memory` is still
  guarded.

## Executable proof
`tests/Metatron.Tests/EncryptionFailClosedTests.cs` (the attack/regression suite): the fail-open hole is
closed (file + no password + no opt-in throws an actionable error naming `Password` and
`AllowUnencryptedAtRest`, and no file is created - proven RED before the guard, GREEN after); empty password
is refused like null; the explicit opt-in opens and round-trips; a password opens without the opt-in;
`:memory:` and the in-memory URI forms are exempt; a file named like "memory" is still refused.

`tests/Metatron.Tests/EncryptionEngagedGuardTests.cs` (the M-05 engaged-proof): the ATTACK feeds the guard
the exact post-open state a non-mc bundle leaves - a real **plaintext** file under a password-configured
factory - and asserts it fails closed naming the file, "PLAINTEXT", and `e_sqlite3mc` (proven RED with the
guard neutered, GREEN with it); a genuinely encrypted file passes the guard and round-trips (no false
positive); and the guard is a no-op with no password and for `:memory:`.

## Consequences
- (+) The "encrypted at rest" claim is now **true by default** - a consumer cannot accidentally ship plaintext.
- (+) The intentional unencrypted cases stay available behind one self-documenting flag.
- (−) Existing callers who relied on the implicit-plaintext default must add `AllowUnencryptedAtRest = true`
  (or a password). The blast radius inside this repo (tests + samples that deliberately exercise the
  unencrypted path) was updated in the same change; downstream consumers get a loud, actionable message rather
  than silent breakage.

**Versioning:** additive public surface - one new `SqliteDatabaseOptions` property - but a behavioral break
(a previously-silent plaintext open now throws). Acceptable on the `0.x` line. Ships in the next
release-hardening minor bump; consumers opening a file-backed store with no password must add
`AllowUnencryptedAtRest = true` or supply a key.
