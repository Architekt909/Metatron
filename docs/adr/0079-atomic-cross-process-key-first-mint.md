# ADR-0079 - Metatron: OS-keystore and file key providers mint the first key ATOMICALLY across processes

**Status:** Accepted · **Superseded in part by [ADR-0118](0118-key-providers-hand-back-only-a-durable-key.md)** (the lock lives in the user database's home, striped; a lock that cannot be made refuses the mint)
**Date:** 2026-07-12
**Supersedes the reasoning of:** the round-1 M-51 / M-52 conclusion that `UnprotectedFileKeyProvider`'s
`File.Move`-based "first writer wins" publish was reference-correct (it is not, on Unix - see Context).
**Relates to:** ADR-0074 (race-safe per-stream data-key mint via SQLite `INSERT … ON CONFLICT` - the same
"first-mint must be atomic" principle, one layer down, where SQLite provides the primitive), ADR-0029/B-06
(directory-entry durability), ADR-0035 (fail-closed encryption at rest).

## Context
Metatron's key providers hand a store the master/scope keys that protect it. The **very first** creation of a
named key is a cross-process race: multiple processes that open the *same* store at once (the canonical case is
a consumer whose flight-recorder hook fires as a separate process alongside its main process - e.g. [internal project])
each call `GetOrCreateKey(name)` for the first time simultaneously. If two processes end up with *different*
first keys, whichever key does not win the store is orphaned, and every byte the losing process encrypted under
it becomes permanently undecryptable - silent data loss.

Round 4's cross-model audit found two providers get this wrong, and both had been mis-dispositioned by earlier
rounds:

- **`UnprotectedFileKeyProvider` (F29).** It writes the key to a fsync'd temp file and publishes it with
  `File.Move(temp, final)`, whose comment claimed "the rename … fails if the key already exists, so a concurrent
  creator's key is never clobbered." On **Unix** that is false: .NET implements two-argument `File.Move` as an
  `LStat`-then-`rename(2)`, and POSIX `rename` **silently replaces** the destination. Two racing creators both
  pass the existence check and the second clobbers the first's already-returned key. Rounds 1–2 trusted this
  exact pattern as the correct template (M-51 / M-52); the `File.Move` non-atomicity was never examined. (Windows
  is unaffected - its `File.Move` maps to `MoveFileEx` without `REPLACE_EXISTING`, which is atomic-fail-if-exists.)

- **`LibsecretKeyProvider` (F17).** It mints, stores, then re-reads, relying on "a store with matching attributes
  replaces, so racing creators converge on whichever store landed last." But its lock is **per-process**, and the
  Secret Service `store` is replace-only with no create-if-absent. Interleaving `A.store(kA) → A.reread=kA →
  B.store(kB) → B.reread=kB` leaves the store holding `kB` while process A returned `kA` - A's data is orphaned.
  Round 3 marked this class **LIKELY-FALSE** on the reasoning "reads back after store → converge"; that
  refutation does not hold for the interleaving above.

Pushing the fix onto consumers ("do the first mint once, single-threaded, before fanning out") is rejected:
Metatron's contract is that it is safe under concurrent multi-process use, and real consumers fan out processes
onto one store by design. The kernel must make first-mint atomic itself.

## Decision
First-key creation is made atomic across processes in each provider, using the strongest primitive that backend
offers, and failing **closed** on any uncertain filesystem/keystore state (a key is never published on an
indeterminate result):

1. **File provider - atomic no-clobber publish.** Publishing the fsync'd temp uses a new
   `DurableFileSystem.PublishNoClobber(temp, final)`:
   - **Windows:** `File.Move` (already `MoveFileEx` without `REPLACE_EXISTING` - atomic, fails if the final exists).
   - **Unix:** `link(2)` (create `final` as a hard link to `temp` - atomic, and fails with `EEXIST` if `final`
     already exists, the no-clobber guarantee `rename` cannot give), then unlink the temp name best-effort. `EINTR`
     is retried; any other errno (`ENOSPC`, `EACCES`/`EPERM`, `EXDEV`, `EROFS`, `ENOENT`) throws `IOException` -
     fail closed. On `EEXIST` the loser converges by reading the winner's key (the existing catch path).
   The temp is still fsync'd first and the parent directory fsync'd after, so power-loss durability (B-06) is
   unchanged - only the *publish* step is hardened.

2. **Libsecret provider - cross-process advisory lock around the mint.** The lookup-or-mint runs under a
   `flock(2)` `LOCK_EX` on a per-user lock file keyed by a hash of the schema + key name (so distinct keys never
   contend). Inside the lock the provider re-runs the lookup (another process may have minted while it waited) and
   only mints if still absent. `flock` is released automatically on close **and on process death**, so a crashed
   holder leaves no stale lock. The lock file lives under `XDG_RUNTIME_DIR` when set (per-session tmpfs, which
   supports advisory locks), else a Metatron cache subdirectory. The existing in-process `lock` stays for
   thread-safety within a process; the file lock adds the cross-process serialization the Secret Service API cannot.

3. **The M-51 / M-52 conclusion is superseded** for the publish step: `File.Move(overwrite:false)` is documented
   here as NOT a cross-process-atomic no-clobber on Unix, and must not be used as one anywhere in the codebase.

The Mac keychain and DPAPI providers are unaffected: they create per-name items through OS APIs whose first-write
semantics do not exhibit this replace-only race in the same way (tracked separately; no change here).

**Versioning:** a code change (bug fix) → patch bump under AUTO-PUBLISH; all four packages in lockstep.

## Consequences
- (+) A store opened concurrently from multiple processes can no longer end up with divergent first keys and
  orphaned ciphertext - the failure mode that also underlies the known [internal project] cross-process concern.
- (+) The no-clobber publish is a small, centralized primitive (`DurableFileSystem.PublishNoClobber`) reused
  wherever a file must be published first-writer-wins, so the Unix `File.Move` footgun cannot recur silently.
- (+) Both fixes fail closed: an indeterminate filesystem/keystore result throws rather than publishing a key on
  a guess.
- (−) The libsecret path adds a lock file under the user's runtime/cache dir and a `flock` P/Invoke - one more
  moving part on Linux. It is released on process death (no stale-lock deadlock), and degrades to the prior
  re-read behavior only on the exotic case of a filesystem that cannot advisory-lock (documented, not silent).
- (−) The file provider's Unix publish now uses `link(2)` + unlink rather than a single `rename`; a crash between
  the link and the unlink leaves a harmless temp sibling (swept on the next mint), never an unpublished key.
- **Verification:** the no-clobber primitive is unit-tested deterministically (an existing final is never
  replaced and survives byte-for-byte; an absent final is created and the temp removed). The Windows branch runs
  in the default gate; the Unix `link` branch and the libsecret `flock` path are exercised on the Linux/macOS
  cross-platform run. The concurrent race itself composes correctly on top of the atomic primitive.
