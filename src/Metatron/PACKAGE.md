# Metatron

**An embedded, encrypted event-sourcing library for .NET 10. No server, exact replay.**

Most apps store only where things stand now. Metatron stores what *happened*: every change is an event added to
the end of a log, and your current state is computed from those events. You keep the whole history, so you can see
how any state came about, rebuild it as it was at any earlier point, and check that nobody changed the record.

This package is the core: events, projections, replay to any point in the log, catching up on new events, and
changing an event's shape safely over time. It does no I/O. For the encrypted store, add **Metatron.Sqlite**:

```sh
dotnet add package Metatron
dotnet add package Metatron.Sqlite
```

The four packages share one version: **Metatron** (the core), **Metatron.Sqlite** (the encrypted store),
**Metatron.Testing** (test helpers) and **Metatron.Tool** (the `metatron` inspector).

- Source, guides and runnable samples: https://github.com/Architekt909/Metatron
- MIT License.

_Pre-1.0 (`0.x`): the public API may still change between versions._
