---
title: "Metatron: embedded, encrypted event sourcing for .NET"
_appTitle: ""
---

# Metatron

Metatron is an embedded, encrypted event-sourcing library for .NET 10. It keeps every change as an event in one
encrypted SQLite file inside your process, and computes your state from those events.

```sh
dotnet add package Metatron
dotnet add package Metatron.Sqlite
```

The source, the issues and the full README are on [GitHub](https://github.com/Architekt909/Metatron).

## New here? Start with Getting started

[Getting started](guides/getting-started.md) builds a first program step by step: it gets keys from your operating
system's key store, opens an encrypted store, appends events, folds them into state, and reads them back.

## Then read the guides

- **[The essentials](guides/essentials/keys.md).** Seven short pages on what every program must get right: keys,
  opening and closing, event kinds, projections, concurrent writers, errors and backups.
- **[Scenarios](guides/scenarios/index.md).** Thirteen task pages: react to new events as they are appended, save a
  game, record an AI agent's run, forget a user's data, change an event's shape, replicate and restore, test your
  code, and more.
- **[Concepts](guides/concepts.md).** One page on the ideas behind the library and why it works the way it does.
- **[A guide to the samples](guides/samples.md).** What each of the runnable sample programs teaches, in plain words
  and technically.

Curious how an AI-written library was built and checked? [How it's made](how-its-made.md) collects the stories.

## The API reference

The [API reference](xref:Metatron) lists the public types of the packages, built from the XML documentation in
their source:

- `Metatron`: the event log, fold and replay, serialization, the diagnostic trace and the ports.
- `Metatron.Sqlite`: the encrypted SQLite store and the key providers.
- `Metatron.Testing`: in-memory doubles for tests.

`Metatron.Tool` has no public types. It is the read-only `metatron` command, and the repository's
[README](https://github.com/Architekt909/Metatron#readme) documents it.

The design behind the API is in the repository's [design decisions](https://github.com/Architekt909/Metatron/tree/main/docs/adr) and
[specifications](https://github.com/Architekt909/Metatron/tree/main/docs/specs).
