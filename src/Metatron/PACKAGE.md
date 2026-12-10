# Metatron

**Domain-agnostic event-sourcing foundation for .NET 10: the pure core.**

Append-only event-log ports (`IEventLog` / `IEventSink` / `IProjection`), a stable-`kind`
serialization registry with upcasting, fold/replay with exact replay-to-sequence (time travel),
a checkpointed catch-up pump, an in-process append notifier, and the common ports (clock, id,
keys, config, log). Pure C#, no I/O and no vendor types; the encrypted storage lives in
`Metatron.Sqlite`.

One of four packages, versioned in lockstep: **Metatron** (core), **Metatron.Sqlite** (encrypted
SQLite store), **Metatron.Testing** (in-memory test doubles), **Metatron.Tool** (read-only CLI).

- Repository, design docs, and a runnable quickstart: https://github.com/Architekt909/Metatron
- MIT License.

_Pre-1.0 (`0.x`): the public API may shift between versions as it settles. See the repository for how to reference it._
