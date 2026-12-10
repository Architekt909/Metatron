# ADR-0106 - nuget.org gets the private feed's own packages, and a package stamps no clone

**Status:** Accepted. **Superseded in part by [ADR-0114](0114-nuget-org-gets-a-fresh-pack-of-the-export.md)**
(decision 1, and the push in decision 3).
**Date:** 2026-12-08
**Implements:** ADR-0091 decision 2 ("A public release publishes to nuget.org").

## Decision

1. **One package id and version has one content, on both feeds.** A release to nuget.org pushes the `.nupkg` files the
   private GitHub Packages feed already holds for that version. It never pushes a second build of the same version.
   nuget.org adds its own repository signature to every package it serves; every other entry is the private feed's.
2. **A package records nothing about the clone it was built in.** The packages embed every source file in their PDBs
   and carry no Source Link map. The informational version is the bare version (`0.54.4`, with no `+<commit>`). The
   nuspec's `<repository>` element holds the type and URL only, with no commit and no branch.
3. **The release job proves the bytes before it pushes.** `scripts/release-nuget-org.cs`, run by a `.ps1` and a `.sh`
   launcher, does these steps in order:
   - It refuses when the nuget.org key or the private feed token is unset.
   - It refuses when the tree is not the root of a clone, has no commit, is not clean, or tracks any path the export
     deletes. So it runs only against a committed export tree, never the internal checkout.
   - It packs a fresh clone of that commit and downloads the private feed's copies of the same version.
   - It compares every entry of all four packages, except the ones `PackageComparison.ByDesign` lists, each with
     its reason.
   - Only when all four packages are equal does it push each private `.nupkg`, and then its `.snupkg`, Metatron first.
   - `--dry-run` stops before the first push. `--out` keeps the files.
4. **The job, its launchers and its code stay out of the public export.** The release is the maintainer's act, so its
   tooling stays out of the published tree.
5. **Version 0.54.4 carries the property change.** It changes every PDB and nuspec, so it is a patch release.

## Why

- The private feed and nuget.org must never disagree about what `Metatron 0.54.4` is. A consumer moving from one feed
  to the other gets the same assemblies, and a bug report names one artefact.
- A package built in the internal checkout stamped that checkout's commit and a Source Link map to the private
  repository. The same commit built from the public clone gave a different package under the same version. With
  nothing of the clone stamped, every entry of the packages is equal whatever the clone's path, branch or origin
  (measured: every entry of all eight `.nupkg` and `.snupkg` files equal across three clones; the zip files
  themselves differ, which is why the job compares entries and pushes the private feed's file).
- `EnableSourceLink=false` alone still left the commit in the nuspec: NuGet copies the SDK's git query
  (`SourceRevisionId`) into `RepositoryCommit`. `Directory.Build.targets` clears `RepositoryCommit` just before the
  nuspec is written.
- "Not on the private feed" and "could not read the private feed" call for different actions, so the job never treats
  one as the other. NuGet's shared HTTP cache can answer a private-feed read without checking the token (measured: a
  missing token and a bad token both exited 0 on a warm cache). So each read gets its own empty cache folder, and the
  job reports "absent" only after a search that read the feed lists the id without that version.
- No child process the job starts gets the key except the push, and the push gets it in its environment, never as an
  argument, so it shows in no message and no process list.

## Consequences

- A release to nuget.org happens after the landing has published that version to the private feed. Until then, the
  dry run stops with "not on the private feed".
- Debugging a package gives the embedded sources directly; there is no Source Link download.
- ADR-0084 says a SourceLink build appends `+<git-sha>` to the informational version. These packages no longer do.
  The trim that ADR decided stays, for builds that set their own informational version.
- The job is the maintainer's. Its first real run, and the claiming of the package ids on nuget.org, are owner-gated
  steps of GitHub issue #130.

## Alternatives considered

- **Push a fresh pack of the export to nuget.org.** Rejected: it would put a second set of bytes under a version the
  private feed already holds.
- **Read the feeds with the NuGet client library (`NuGet.Protocol`).** Rejected: its reference would sit in the
  scripts project file, which ships in the export, for code that does not. The SDK's `dotnet package download`,
  `dotnet package search` and `dotnet nuget push` do the same work with no new dependency.
- **Derive the package list at run time from the build files.** Rejected: a release would then depend on parsing an
  MSBuild condition. A proving test fails instead when the job's list and the build's lists differ.
