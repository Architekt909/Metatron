# ADR-0114: nuget.org gets a fresh pack of the export, proven equal to the private feed's but for the repository link

**Status:** Accepted
**Date:** 2026-12-09
**Supersedes in part:** [ADR-0106](0106-nuget-org-gets-the-private-feeds-own-packages.md), decision 1 and the push in
decision 3. Its decisions 2, 4 and 5 stand.

## Decision

1. **The release pushes what it packed.** `scripts/release-nuget-org.*` pushes the `.nupkg` and `.snupkg` files it packs
   from the committed public export, the same files it compared and searched. It never pushes the private feed's file.
2. **The proof before the push allows one difference.** Before the first push, the job compares each package's `.nupkg` with the private feed's
   copy of the same version, entry by entry, but for the packaging parts ADR-0106 leaves out by design (`_rels/.rels`,
   `[Content_Types].xml`, the `.psmdcp` core properties and `.signature.p7s`). In the nuspec and the package readme, the private copy may
   name the private repository's address where the pack names `github.com/Architekt909/Metatron`, where the address ends
   (no GitHub name character follows it but a `.git` suffix or a closing period). The job replaces that address in the
   private copy's bytes, then compares byte for byte. Every other compared entry must be byte-equal. Any
   other difference refuses the run before the first push. The `.snupkg` is searched (decision 4), not compared: the
   private feed holds no `.snupkg`.
3. **An assembly names no repository.** The packages no longer carry the SDK's `RepositoryUrl` assembly attribute
   (`GenerateRepositoryUrlAttribute` is false). The repository address then reaches only the nuspec and the readme.
   Version 0.55.4 carries this change.
4. **No pushed file names the private repository.** Before the first push, the job searches every file it would push, the
   `.nupkg` and the `.snupkg`, entry by entry, for the private repository's name in any letter case, in ASCII, UTF-16 or
   UTF-32. A find refuses the run before the first push.

## Why

- The owner ruled that this repository's own files name the private repository, and that the public export names the
  public one (the owner, 2026-12-09). GitHub Packages connects a pushed NuGet package to the repository its `RepositoryUrl` names
  (GitHub Docs, "Working with the NuGet registry"), so new private versions must never name the public repository.
- Under ADR-0106 the release pushed the private feed's own file. Once that file names the private repository, every
  release would refuse on the nuspec, or would put a link to a private repository on nuget.org. The owner chose a fresh
  pack, proven equal but for the address (the owner, 2026-12-09).
- The SDK writes `RepositoryUrl` into every assembly by default. Measured on 0.55.3: changing only the address changed 27
  entries of the eight package files, every `.dll` and `.pdb` among them. With the attribute off, the address reaches only
  the nuspec and the readme.
- The code a consumer installs stays the same on both feeds: every assembly and documentation file in the `.nupkg` is
  proven byte-equal before anything is pushed. The `.snupkg`'s PDBs are searched, not compared.

## Consequences

- From 0.55.4 on, a version's private `.nupkg` and its nuget.org copy differ, among the compared entries, only in the
  repository link of the nuspec and the readme.
- Versions 0.54.4 to 0.55.3 name the public address on both sides and stamp no commit, so they compare as equal. An
  older version stamps its build commit and is refused.
- Measured on real packs of 0.55.4 (two clones of one commit, the second naming the private address): only the eight
  nuspecs and the four readmes differed, and every `.dll` and `.pdb` was byte-equal.

## Alternatives considered

- **Keep the public address in the package metadata, and the same bytes on both feeds.** Rejected by the owner: once the
  public repository exists, every new private version would connect to it.
- **Edit the private file's nuspec and readme, and push that.** Rejected: it would push a package no build produced. The
  fresh pack is what `dotnet pack` makes from the export.
- **Leave the address out of the packages.** Rejected: nuget.org would then show no link to the source.
