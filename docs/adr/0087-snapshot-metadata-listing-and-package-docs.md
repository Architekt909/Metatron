# ADR-0087 - Metatron: list snapshot metadata without the blobs, and ship XML docs in every package

**Status:** Accepted
**Date:** 2026-09-14
**Refines:** ADR-0007 (substrate lifecycle - snapshots) and ADR-0047 (snapshot resume reads one blob). Additive: a new
`ISnapshotStore` member with a default body and a new `SnapshotInfo` record. No change to existing members, the on-disk
`snapshots` schema, or resume semantics. Requested by [internal project] over ISLC (ask r5459).

## Context
A consumer that keeps several snapshot watermarks per projection needs to decide which to delete (retention) and to
report how much space they use. The only way to enumerate snapshots is `ISnapshotStore.List(name)`, and
`SqliteSnapshotStore.List` selects the `state` BLOB of every row and copies each into a `byte[]`. To learn only
watermarks and sizes, the consumer has to hold every captured state in memory at once. On a `:memory:` or
Exclusive-locking store, reads also run under the writer gate, so that load blocks appends for its whole duration.
ADR-0047 removed the same O(N)-blobs cost from the resume path; retention and size reporting still have it.

Separately, [internal project] found that the `Metatron.Sqlite` package carries no `Metatron.Sqlite.xml`. Only the core `Metatron`
project set `GenerateDocumentationFile` (in `src/Metatron/Directory.Build.props`, with the comment "adapters and tests
don't gen docs"). So `Metatron.Sqlite`, `Metatron.Testing` and `Metatron.Tool` shipped no API docs, and consumers could
not read documented semantics such as the snapshot store's locking from their IDE. `GenerateDocumentationFile` is also
what makes the compiler report CS1591 (missing XML doc on a public member), so those three packages never enforced the
repository's public-API documentation rule, although every public member was expected to be documented.

## Decision
1. **Metadata listing.** Add to the port:

   ```csharp
   // ISnapshotStore
   IReadOnlyList<SnapshotInfo> ListInfo(string projectionName);

   public sealed record SnapshotInfo
   {
       public required string ProjectionName { get; init; }
       public required long ThroughSequence { get; init; }
       public required DateTimeOffset CreatedAt { get; init; }
       public int StateVersion { get; init; }
       public required long StateLength { get; init; }   // the state blob's byte count
   }
   ```

   `ListInfo` returns exactly the snapshots `List` returns, in the same ascending-watermark order, with the blob
   replaced by its length. It is a **default interface method** that builds the result from `List`, so an existing
   third-party `ISnapshotStore` keeps compiling (and pays the old cost until it overrides). `SqliteSnapshotStore`
   overrides it with `SELECT through_sequence, created_at, state_version, length(state)`, which never selects the
   `state` column; SQLite answers `length()` of a BLOB from the size recorded in the row's header instead of loading
   the value (its `OP_Column` length-argument optimization - INFERRED from SQLite's implementation, not measured here).
   `InMemorySnapshotStore` overrides it without copying any bytes.

   `StateLength` is kept because [internal project] reports snapshot size per projection. A cross-projection form and a ranged
   `DeleteBefore` were offered and declined by the requester: its host iterates its own projection names and deletes
   a handful of watermarks with `Delete`.

2. **XML docs in every shipped package.** Set `GenerateDocumentationFile` in the root `Directory.Build.props` group that
   already scopes package metadata to `Metatron`, `Metatron.Sqlite`, `Metatron.Testing` and `Metatron.Tool`. Each
   package then carries its `.xml` in `lib/net10.0`, and CS1591 fires for all four. With the strict profile's
   warnings-as-errors, it is a build error for the three strict packages (`Metatron.Tool` is outside the strict
   profile, so there it is a warning). Test and sample projects stay out.

   > **Corrected 2026-09-27.** `Metatron.Tool` is now on the strict profile too (the quality sweep, GitHub #85: the
   > profile's name list had omitted the one shipped package it did not name, while its comment said "all four"), so
   > CS1591 is a build error for all four packages. Nothing in this decision changes; only that parenthesis is stale.

## Consequences
- Retention and size reporting cost one metadata row per snapshot instead of one blob per snapshot.
- A third-party snapshot store gets correct results from `ListInfo` immediately and can override it for speed.
- The `Metatron.Sqlite`, `Metatron.Testing` and `Metatron.Tool` packages ship API documentation, and an undocumented
  public member in them now fails the build (or warns, for the tool) instead of shipping silently.
- The public API grows by one interface member and one record, recorded in the public-API approval fixtures.
