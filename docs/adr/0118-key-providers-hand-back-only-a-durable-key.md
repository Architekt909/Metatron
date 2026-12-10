# ADR-0118: key providers hand back only a durable key, lock the first mint in the user's home, and revoke only what they can prove

**Status:** Accepted · **Superseded in part by [ADR-0129](0129-key-providers-read-collection-locks-live-and-refuse-key-file-links.md)** (a DPAPI revoke refuses a key file that is a link; a libsecret revoke refuses an empty search beside a collection that reads as locked or cannot be read, so the residual at lines 95-97 refuses now, except for a closed KeePassXC database)
**Date:** 2026-12-09
**Supersedes in part:** [ADR-0079](0079-atomic-cross-process-key-first-mint.md): its lock location (the lock file
"lives under `XDG_RUNTIME_DIR` when set ..., else a Metatron cache subdirectory") and its degradation scope (the
libsecret path "degrades to the prior re-read behavior only on the exotic case of a filesystem that cannot
advisory-lock"). The no-clobber publish, the `flock` around the mint and the rest of ADR-0079 stand.

## Context

Four faults sat in the key providers up to 0.55.7.

1. **A file key could be handed back before its folder entry was durable.** `DurableFileSystem.CreateNoClobber`
   wrote and synced the temp file, published it with `link(2)` (POSIX) or `File.Move` without replace (Windows), and
   only then opened the key directory to sync it. A key directory this user may write but not read (mode 0300) let
   the publish succeed and the directory open fail; the provider caught that `IOException`, saw the file it had just
   published, and handed its key back, so the store wrote data under a key whose entry a power loss could take away.
   A race loser that found the winner's file read it at once, before anyone had synced the folder.
2. **Two processes could lock different files.** The libsecret first-mint lock lived under `XDG_RUNTIME_DIR`, else
   `XDG_CACHE_HOME`, else `HOME`. Two processes of one user with different environments (a desktop session and a
   service, `sudo -E`, a cron job) computed different lock paths, so the lock serialized nothing between them, and
   each could mint its own first key under one name.
3. **A lock that could not be made let the mint go on without it.** A lock directory or file the process could not
   create or open was treated like a filesystem without advisory locks: the mint went ahead unlocked.
4. **A revoke could return while the key still existed.** The DPAPI provider asked `File.Exists` first and returned
   when it said no, but `File.Exists` also says no for a file it is not allowed to see and for a drive that is not
   mounted. The libsecret provider cleared the item and returned, though a locked keyring makes the clear a no-op.

## Decision

1. **A created key file is handed back only after its folder entry is durable.** On POSIX the create opens the key
   directory (`O_RDONLY | O_DIRECTORY | O_CLOEXEC`) before it writes anything, and refuses with nothing written when
   it cannot. After the publish it fsyncs that directory on both outcomes, `Created` and `AlreadyExisted`, so a race
   loser also reads the winner's key only after the entry is synced. When that fsync fails after this call created
   the file, the call removes the file again before it throws, so a retry fails the same way instead of finding an
   unsynced key. When the removal also fails, the error names the file and says no key was handed back. The
   publish's two good outcomes are classified per OS: `EEXIST` from `link(2)`, or the Windows `ERROR_FILE_EXISTS` and
   `ERROR_ALREADY_EXISTS` results. Every other failure is an error.
2. **A key file that already existed is read without a sync.** A store whose key folder this user may only search
   (mode 0100 or 0300) keeps opening. Syncing on every read would refuse those stores and would not prove the entry
   after an earlier fsync error either.
3. **The first-mint lock lives in the home directory the user database gives the process's real user id**:
   `<pw_dir>/.cache/metatron`, from `getpwuid_r(getuid())`, created mode 0700. The environment no longer chooses it,
   so every process of one user agrees on it. `/run/user/<uid>` was rejected: it exists only while a login session
   does, so a service or a cron job may not have it. A user id with no entry, or an entry whose home is not an
   absolute path, refuses the mint.
4. **The lock is striped.** The lock file is one of 256 files, `metatron-mintlock-<hex>.lock`, chosen by the first
   byte of the SHA-256 of the schema and key name ADR-0079 already used. Two names that share a stripe only wait for
   each other. No lock file is ever deleted: deleting one while another process holds or is opening it would let two
   processes hold "the" lock at once, and 256 small files is the whole cost.
5. **While older builds may run beside this one, the mint also takes the old lock.** After the new lock, the mint
   takes the lock at the path the old rule computes for this process, best-effort: when it cannot, it goes on with
   the new lock alone. An older process and a newer one of the same user and environment then still exclude each
   other.
6. **A lock that cannot be made refuses.** A lock directory or lock file that cannot be created or opened throws a
   `CryptographicException` naming the path. Only a filesystem that refuses `flock` itself mints without the lock,
   as ADR-0079 accepted.
7. **A revoke returns normally only when the key is deleted or proven absent.** DPAPI deletes the file and lets the
   OS say why it cannot. A folder that is not found counts as proof only when the same ancestor walk the read uses
   proves the key folder was never created: the key folder itself is missing and a folder above it is a directory.
   Any doubt (the key folder present after all, an ancestor it cannot examine, an ancestor that is a file, no part of
   the path present) throws and says the key may still be recoverable. libsecret clears, then searches the
   name without unlocking, and throws when an item still holds it.
8. **A key folder the file providers create is durable in its parent.** When the unprotected-file or DPAPI provider
   creates its key folder, it creates each missing folder from the top down and syncs the parent of each one it
   created, through the same `DurableFileSystem` sync the publish uses. On Linux and macOS it first opens the nearest
   existing folder, so a parent it cannot read refuses before anything is created, and a folder whose parent sync
   fails is removed again before the error. A folder that already existed is not synced. On Windows the sync is a
   no-op, as everywhere in the library.

## Why

A key is the only thing that can read what was written under it. A key handed back before its entry is durable, two
first keys under one name, and a revoke that reports success over a live key each lose data or leak it, and each
was reachable through normal use: a restrictive folder mode, two environments of one user, a locked keyring.

## Accepted residual

A create whose directory fsync fails after a successful link removes its file again. A caller that read the entry
before that removal already holds the key and never learns of the removal; what it then commits under that key is
unreadable after its next open. Two callers can be in that window: a second opener whose fast-path read falls inside
it, and a race loser whose own publish found the winner's file (`AlreadyExisted`) and whose own directory fsync
succeeded. Both need a device that fails a directory fsync and a concurrent first mint inside one fsync. The code before this change was worse (the creator
itself returned the unsynced key), and no small cure exists: a sync on the read cannot prove the entry after an fsync
error, and a lock around every read is not small.

A process killed between creating a key folder and syncing its parent leaves the folder, and the next create finds
it and does not sync it again. This is the folder twin of a kill between the link and the directory fsync, which
the file publish accepts the same way.

Durability means a plain `fsync` on Linux and macOS and nothing on Windows, as for every other file the library
syncs. macOS's stronger `F_FULLFSYNC` and Windows write-through renames are not used anywhere.

A libsecret revoke trusts an empty search after the clear. A Secret Service that leaves locked collections out of
search, such as KeePassXC with one database locked, makes the clear and the search both miss the key, and the revoke
returns while the key survives. The code before this change did the same; it is a separate fix.

## Consequences

- (+) On Linux and macOS a file key is handed back only after its folder entry, and any folder it created, is synced.
- (+) Processes of one user that see the same home directory take the same lock: the environment no longer chooses
  its path.
- (+) A DPAPI revoke returns only after the delete, or after proof that the key was never stored; a libsecret
  revoke returns only when no item it can search still holds the key.
- (-) A Linux process whose user has no user-database entry, or no absolute home, cannot mint a libsecret key. It
  could not mint safely before either.
- (-) Up to 256 lock files stay in `~/.cache/metatron` for good.
- (-) A refused `flock` still mints without the lock and logs nothing, as before.
- **Versioning:** no public signature changes and no stored-format change: a patch bump, all four packages in
  lockstep.
