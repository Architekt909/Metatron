# ADR-0039 - Metatron: CLI error taxonomy (distinct exit codes, no raw vendor leaks, chain-absent and plaintext-export guards)

**Status:** Accepted; decision 5's last sentence superseded by ADR-0093 (2026-09-28); decisions 1 and 2 extended by ADR-0095 (2026-09-28: exit 9, text files and folders) · **Superseded in part by [ADR-0119](0119-a-keyed-store-vouches-only-for-what-its-chain-key-signed.md)** (a keyed store vouches only for what its chain key signed)
**Date:** 2026-06-17
**Builds on:** ADR-0016 (the read-only `metatron` inspector CLI - inspection only, forever), ADR-0017
(tamper-evident hash chain), ADR-0025 (head anchor / tail-truncation), ADR-0018/D3 (cold-archive exports are
plaintext by design), ADR-0007 (prefix truncation only ever removes a prefix). Release-hardening cross-model
audit findings **M-37**, **M-40**, **N-11**, **M-35** (the CLI/footgun cluster).

## Context
The `metatron` CLI is the one piece of Metatron a human operator runs directly, so its error behavior IS the
product's first impression under failure. Four gaps surfaced in the cross-model audit, each confirmed by
*running* the CLI against real failure cases (not by reading code):

- **M-37 - coarse exit codes / a misdiagnosed foreign file.** Every open failure collapsed to exit `2`
  ("failure"), so a script could not tell "wrong path" from "needs a key" from "not a database". Worse, a
  genuinely-foreign file (e.g. a short text file) was reported as "It looks encrypted - pass the key",
  sending the operator chasing a key that does not exist. (The raw vendor `SQLite Error 26: file is not a
  database` leak had already been translated for `inspect` in an earlier fix and at the library `Open()`
  boundary; what remained was the taxonomy.)
- **M-40 - `verify` false positive on a benign sequence gap.** A rolled-back transaction skips an
  AUTOINCREMENT value, leaving a non-contiguous but completely valid log (e.g. sequences 1, 2, 4). `verify`
  treated *any* gap in `lowest..highest` as corruption and returned exit `3`, even though the hash chain
  verified perfectly. The contiguity rule is a pre-chain heuristic; the chain is a strictly stronger
  row-completeness proof (deleting a real middle row breaks the next row's chain link - demonstrated).
- **N-11 - `verify` reports success on a chain-less log.** A pre-0.14 database with the entire
  tamper-evidence layer absent (`chain_hash` NULL on every row, no head anchor) returned exit `0` "OK".
  "No alarm" was read as "all safe" when in truth there was no alarm system installed.
- **M-35 - plaintext export with no acknowledgement.** `metatron export` on an encrypted store, given the
  key, dumped fully-decrypted NDJSON to stdout (commonly captured into a CI log archived in the clear) with
  no confirmation. The *library*'s `ArchiveSegment` already requires `allowPlaintextExport: true` to write a
  plaintext sidecar from an encrypted store; the CLI export had no equivalent guard. Separately, the
  read-only open fell back to read-write on *any* `SqliteException`, broader than the live-WAL case it exists
  for.

## Decision
1. **A distinct, documented exit code per failure class** (`Program.ExitCode`, surfaced in `--help` and the
   adoption-surface spec): `0` ok · `1` usage error · `2` failure (unexpected, uncovered) · `3` verify found
   integrity problems · `4` database file not found · `5` cannot open - encrypted, key missing/wrong · `6` not
   a SQLite/Metatron database (foreign/corrupt) · `7` verify cannot run - no tamper-evident hash chain (N-11).
   A small internal `CliError(exitCode, message)` carries the actionable message and its code from the
   classification site to a single catch in `Run`.
2. **Never leak the raw vendor text; disambiguate 5 vs 6 on the file's own bytes.** `SQLITE_NOTADB (26)`
   covers both "encrypted, wrong/no key" and "foreign file", which the driver cannot tell apart. The CLI peeks
   the first bytes: a cleartext SQLite header → a corrupt *real* DB (`6`); a file smaller than the 100-byte
   SQLite header → far too small to be any database, foreign (`6`); otherwise → most plausibly encrypted
   (`5`). The residual ambiguity (a large foreign binary vs. a real encrypted DB) is inherent without the key,
   and "looks encrypted - try a key" is the right first move there. This fixes the M-37 misdiagnosis of a
   small foreign file.
3. **`verify` fails a gap only when the chain is absent (M-40).** A retained-range gap is reported as a
   problem **only** when the log has no hash chain to prove row-completeness. With a present, validated chain a
   gap is a benign AUTOINCREMENT rollback skip and is **not** failed - a real lost middle row is still caught,
   because the chain link from its successor no longer matches.
4. **A chain-less log makes `verify` fail "cannot verify" (N-11), unless `--allow-legacy`.** When the hash
   chain is entirely absent, `verify` exits `7` with a clear message that the tamper-evidence layer is missing
   \- distinct from `3` (problems found). `--allow-legacy` downgrades this to a printed caveat and lets the
   structural checks report `0`/`3` as before, for operators knowingly inspecting an old log.
5. **`export` requires `--allow-plaintext-export` to write decoded plaintext from an encrypted store (M-35),**
   mirroring the library's `ArchiveSegment(allowPlaintextExport:)`. Without it, exporting an opened encrypted
   database refuses with an actionable message (exit `2`); to stdout it refuses even with the flag unless
   `--force` is also given (a terminal/CI-log is the easiest place to leak the clear text). A plaintext store
   exports unchanged (its data is already in the clear at rest). The read-only → read-write open fallback is
   narrowed to the specific recoverable case (a live-WAL database whose `-shm`/`-wal` sidecar must be
   (re)created), not *any* `SqliteException`.
   > **Superseded in part 2026-09-28 - see ADR-0093.** The inspector no longer has a read-write fallback at all: a
   > read-only open of a live-WAL database with its `-shm` missing succeeds, and a read-write retry recovers a hot
   > journal or a WAL, which writes the database being inspected. A database that needs recovery is now refused.

## Honest scope
- **VERIFIED by running the CLI** against real fixtures (encrypted-no-key, wrong-key, missing-file,
  not-a-db, rollback-gap, chain-less, encrypted-export): each emits the documented message + exit code; no
  raw "file is not a database" appears in any path.
- The 5-vs-6 disambiguation is a best-effort heuristic on file bytes, not a cryptographic identification; the
  short-file case (the one the owner flagged) is decided reliably, and the large-foreign-binary case keeps the
  honest "looks encrypted" guidance.
- M-40 narrows *only* the contiguity heuristic; id-uniqueness, payload-decode, chain, and head-anchor checks
  are unchanged. The chain remains the authority on lost rows.

## Consequences
- (+) Scripts and CI can branch on the specific failure class; operators get advice that matches reality.
- (+) `verify` no longer cries wolf on benign rollback gaps, and no longer blesses a log with no protection.
- (+) An encrypted store cannot be silently turned into plaintext output by one command.
- (−) Callers that pattern-matched the old "everything is exit 2" behavior must adopt the finer codes
  (acceptable on the 0.x line; the CLI is an inspector, not a stable scripting ABI - but documented).
- (−) `export` of an encrypted store now needs an explicit acknowledgement flag; this is the intended
  friction.

**Versioning:** the CLI has no library API surface (it is excluded from the public-API approval golden), so
this is a behavioral change to the tool only. Ships in the next release-hardening minor bump.
