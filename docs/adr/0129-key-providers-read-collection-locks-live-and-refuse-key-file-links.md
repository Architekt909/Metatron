# ADR-0129: key providers read collection locks live and refuse key-file links

**Status:** Accepted
**Date:** 2026-12-10
**Supersedes in part:** [ADR-0118](0118-key-providers-hand-back-only-a-durable-key.md). Decision 7, lines 59-60:
"DPAPI deletes the file and lets the OS say why it cannot." A key file that is a link is now refused before the delete,
and the link and its target stay. Lines 63-64, "libsecret clears, then searches the name without unlocking, and throws
when an item still holds it", are now incomplete: the revoke also throws when the search is empty and a collection the
service lists reads as locked, or cannot be read, or the collections changed between the reads around the search. The accepted residual at lines 95-97, "A libsecret revoke trusts an
empty search after the clear ... it is a separate fix", is false: that fix is this ADR. The consequence at lines
104-105, "a libsecret revoke returns only when no item it can search still holds the key", now also needs two reads that agree
and find no listed collection locked or unreadable. The rest of ADR-0118 stands.
[ADR-0100](0100-a-key-lookup-that-never-mints.md). Decision 2, lines 33-34: the file providers "treat only the
operating system's file-not-found and folder-not-found as absence". Either not-found is now absence only when the entry
at the key path is not a link. Lines 42-43: `secret_service_search_sync` with no flags "unlocks nothing and returns
locked items too. No match is absence." A service may leave a locked collection's items out of a search, so no match
is now absence only when the collections read just before and just after the search agree and none reads as locked,
or cannot be read.
Line 46, "a missing `libsecret`, `glib` or `gobject`": GIO joins that list. The rest of ADR-0100 stands.

## Context

Up to 0.62.0, three faults let a key provider report a key gone or absent while the key still existed.

- **A libsecret answer trusted an empty search (#57126).** The revoke cleared the item, then searched the name with no
  flags, and returned when the search found nothing (`LibsecretKeyProvider.cs:199` at c2daa40c). The lookup and the
  first mint asked the same search (`ThrowIfAnItemHoldsThisName`, `:300-308` at c2daa40c). A Secret Service may leave a
  locked collection's items out of a search, and KeePassXC does so for a locked database (#57126; read in its source,
  not run here). On such a service the clear and the search both miss the item. The revoke then reported a crypto-shred
  that did not happen, the lookup answered absent, and the mint stored a second key beside the hidden one. The held
  proof is red at the base: "Expected a CryptographicException to be thrown because a locked collection may hide an
  item under the name from the search, but no exception was thrown" (linux-keystore run 48470199902).
- **A dangling key-file link read as absent (#67853).** `ReadKeyFileIfPresent` returned null on any
  `FileNotFoundException` (`KeyMaterial.cs:77-80` at c2daa40c). When the key file is a link whose target is missing,
  or sits on a volume that is not mounted, the not-found is about the target. `TryGetKey` answered false, and a
  `NeverMintKeys` open or `SqliteDatabaseKey.GetExistingPassword` threw `StoreKeyMissingException`, whose advice is to
  provision the key. That advice sends the operator to make a new key while the real key sits on the target. (A file
  mint over the link itself refuses and writes nothing; see Consequences.) Measured on Windows and Linux (batch 15
  sheet SC1; result review W8).
- **A DPAPI revoke deleted a link (#67854).** `RevokeKey` called `File.Delete` on the key path (`DpapiKeyProvider.cs:137`
  at c2daa40c). That removes a link, not its target, so the revoke returned while the protected blob stayed at the
  target and still unprotected (result review W12, Windows).

One more sentence was missing. The file providers' `GetOrCreateKey` mints whenever no key file is found, an unmounted
volume included, and nothing said so (batch 15 sheet SC2, ruled a documentation fault).

## Decision

1. **One proof decides libsecret absence.** `ProveNoItemHoldsThisName` in `LibsecretKeyProvider.cs` runs three steps
   in order: it reads every listed collection with its lock state, searches the name, and reads the collections again.
   - A search that finds an item throws first, with the words that case had before: the revoke's "still holds an item
     under this name after the clear" and the lookup's "holds an item ... but returned no password".
   - An empty search when the two reads disagree throws `CryptographicException`: a collection that appears, goes,
     locks or unlocks between them may have hidden an item from the search. The message carries
     `CollectionsChangedDuringCall`, "the Secret Service's collections changed during the call", names each changed
     collection with its state at each read, and asks for a retry (result review of PR #207, finding 1: a database that
     opens between the empty search and the second read was not seen).
   - An empty search beside a collection the reads report as locked or unreadable throws `CryptographicException`. The
     message names each such collection by object path, and the cause when its state could not be read.
   - Each refusal also carries `CannotProveGone`, "cannot prove the key is gone", for a revoke, or `CannotProveAbsent`,
     "cannot prove the key is absent", for a lookup or a mint.
   - Otherwise, when the two reads agree and no collection is locked or unreadable, it returns.

   Three callers use it. `RevokeKey` calls it after the clear. `TryGetKey` calls it before it returns false.
   `GetOrCreateKey` calls it inside the cross-process mint lock, before it stores. Reading before and after the search, and comparing the reads, closes the window around it: a collection hides an
   item from the proof only when it locks after the first read and unlocks again before the second, or goes and comes
   back between them.
2. **The lock read is live.** `ReadCollectionLocks` (`LibsecretKeyProvider.Collections.cs`) takes libsecret's own
   default service with `secret_service_get_sync` and `SECRET_SERVICE_NONE`, so it asks the connection, bus name and
   object path the search asks. It then calls `org.freedesktop.DBus.Properties.Get` through
   `g_dbus_connection_call_sync`, one round trip per property:
   - the service's `Collections` property, which must be an object-path array, "ao";
   - each listed collection's `Locked` property.

   A collection may hide items when its `Locked` reads true, when the call fails, or when the value is not a boolean.
   A failed read of the list, or a list of the wrong type, throws. The provider binds only fixed-argument GLib and GIO
   calls, never `g_variant_new` or `g_variant_get`, and frees each reply, value, array and service in a `finally`. Each
   call uses GDBus's default timeout, which GLib sets at 25 s; the result review measured 50 243 ms for one collection
   whose `Locked` read never answered, over the two reads. `libgio-2.0` joins the native resolver and the
   missing-library message.
3. **A not-found through a key-file link is not absence.** In `KeyMaterial.ReadKeyFileIfPresent`, one catch takes both
   the file-not-found and the folder-not-found, and first asks whether the entry at the key path is a link. A link
   throws `CryptographicException` that names the link and its recorded target, in one of two forms:
   - the target could not be reached at the check (missing, on a volume that is not mounted, denied, or a link loop);
   - the target was present at the check, so the link or its target changed during the read; retry.

   An entry that cannot be examined throws with the "could not be examined" words. Only when the entry is not a link
   does the old rule run: a file-not-found is absence, and a folder-not-found is absence only when the ancestor walk
   proves the key folder was never created.
4. **One reader decides "is it a link".** `KeyMaterial.LinkAt` replaces `IsDanglingLink`. It rules out a missing
   entry first, because a missing path's attributes read as -1 and set the reparse-point flag. An entry without that
   flag is no link. When `LinkTarget` reads null, `ResolveLinkTarget(false)` tells a
   reparse point that is not a link (null) from a link whose target could not be read (it throws). So an
   unreadable link is refused, not taken for a plain file (result review S3, cured in 55c63583). `LeadsNowhere` is
   true when the final target does not exist or cannot be followed. The ancestor walk uses the same reader.
5. **A DPAPI revoke refuses a key file that is a link.** `DpapiKeyProvider.RevokeKey` asks `LinkAt` before
   `File.Delete`. Any link the check finds, live or dangling, throws `CryptographicException` that names the link and
   the target it records. The target may itself be a link, so the remedy names the file to delete by where the chain
   ends (result review of PR #207, finding 3):
   - when the chain can be followed to a file, the message names that final file, says to delete it if it holds the
     key, then remove the link and retry;
   - when it cannot, the message says to follow every link from the key file to the final file and delete that file,
     not an intermediate link.

   The link and the target stay. `PathLink.FinalTarget` carries the full path of the entry at the end of the chain, or
   null when it leads nowhere. An entry that cannot be examined falls to the existing "Could not revoke (delete)"
   refusal. `UnprotectedFileKeyProvider` has no revoke, so it has no such road.
6. **The file mint says what it does.** Both file providers' `GetOrCreateKey` remarks and the key-providers spec say:
   "GetOrCreateKey creates a missing key folder and mints a new key whenever no key file is found there, so a key folder
   whose volume is not mounted can receive a new key; an existing deployment should open with the lookup that refuses an
   absent key." No code changes for this.

Each new refusal says "Failing closed".

## Why

A revoke that reports a key gone while it survives breaks a crypto-shred: each copy of the data stays readable. A
lookup that reports a key absent sends its caller to provision a new key over a lost one, and a mint that stores beside
a hidden key splits the data between two keys. A refusal costs an unlock, or a mount, and a retry.

## Consequences

- New refusals, each a `CryptographicException`:
  - `LibsecretKeyProvider.RevokeKey`, `TryGetKey` and a first `GetOrCreateKey`, when the search finds no item and a
    listed collection reads as locked or cannot be read. On GNOME Keyring this includes a locked collection that holds
    no Metatron key. That is accepted: the message names the collection, and an unlock and a retry clear it.
  - The same three, when the search finds no item and the collections changed between the two reads. A retry clears
    it once the collections hold still.
  - The same three, when the service's collection list cannot be read or is not an object-path array.
  - `DpapiKeyProvider.TryGetKey` and `UnprotectedFileKeyProvider.TryGetKey`, when the key file is a link and the read
    found no file through it, or the link's target cannot be read. Through `StoreKeyPolicy`, a `NeverMintKeys` open and
    `GetExistingPassword` now throw this `CryptographicException` where they threw `StoreKeyMissingException`.
  - `DpapiKeyProvider.RevokeKey`, when the key file is a link.
- A shred or revoke of a scope calls the provider's revoke after the local tombstone is durable
  (`SqliteEventStore.PayloadKeys.cs`). A refusal there reaches the caller with the tombstone in place. The tombstone keeps `wrap_codec` 3, so a retry revokes again and repeats the proof.
- Cost: one property call for the list and one per collection, twice per proof. A revoke always runs the proof; a
  lookup or a mint runs it only after a lookup that returned no password. The found road is unchanged.
- A file mint over a dangling key-file link still refuses with the older words, "was removed 2 times"
  (`KeyFileMint.cs`), and writes nothing over the link.
- **Versioning:** no public signature changes; the new members are private or internal, and the public API fixtures do
  not move. The new refusals change public behaviour, so this ships as a minor, 0.63.0, all four packages in lockstep.
- Rejected: libsecret's `secret_service_load_collections_sync` with `secret_collection_get_locked`. Its collection
  objects load every item, and their `Locked` value is a proxy cache that only `PropertiesChanged` signals refresh. A
  live `Properties.Get` per collection reads no item and no cache. The result review measured that the read is live: a
  fake service that sends no signal turned the same provider instance from returning to refusing (L9).
- Rejected: deleting the link's target on a DPAPI revoke. A revoke should not follow a link to erase a file outside the
  key folder.
- Rejected: refusing only for a collection that holds the name. A locked collection hides which names it holds, so the
  proof cannot tell.
- Open: a database that KeePassXC has closed is not in the service's `Collections` list. With no listed collection, the
  proof sees nothing locked: a revoke returns, a lookup answers absent, and a mint stores (result review L1).
- Open: a collection that locks after the first read and unlocks before the second, or goes and comes back between
  them, hides an item from the proof: both reads see the same state.
- Open: KeePassXC with its recycle bin on, its default, moves a revoked item to the bin. A recycled entry has no
  Secret Service item, so the search cannot find it, both reads see nothing locked, and the revoke returns while the
  key stays restorable from KeePassXC (KeePassXC 2.7.10 source, read; result review P1). No signal a Secret Service
  client can read tells a recycled item from a deleted one. The remedy is in the spec and the `RevokeKey` remarks:
  permanently delete that one recycled entry (or turn the recycle bin off for the database that holds Metatron keys).
  Emptying the whole bin is not the remedy: it also destroys unrelated entries (result review of PR #207, finding 2).
- Open (result review S4): a DPAPI revoke of a link follows the target to its end before it refuses
  (`KeyMaterial.LinkAt`); the refusal uses the answer only to name the final file. Measured on Windows: a link to an
  unreachable share refused after 21 033 ms; the base returned in 1 ms and deleted the link.
- Open (result review S5): on Linux, a link whose recorded target is `missing/../real.key`, with `real.key` present,
  gets the "changed during the read" words. .NET normalizes `..` before it follows the final target, and the kernel
  cannot pass the missing folder. The refusal holds; its cause is wrong, and a retry does not heal
  it.
- Open (result review of PR #207, finding 4): the lock reads always ask the session's D-Bus Secret Service, even where
  libsecret keeps the items in its own file backend, as it can in a Flatpak or Snap sandbox. There the clear and the
  search act on the file store while the reads ask the desktop service. A locked or unreadable collection in the
  desktop service, which cannot hold these items, then makes a completed revoke, a lookup or a mint refuse; and when
  the reads cannot reach the service at all, every proof refuses. An unlock and a retry heal the first case. Making
  the reads follow libsecret's backend choice is a separate change that must keep existing keys reachable.
- Open (result review S6): the proof has no overall deadline. Each `Locked` read can wait 25 s, so C collections that
  each hang cost about 2 x C x 25 s, while the provider's gate is held. The refusal then comes.
