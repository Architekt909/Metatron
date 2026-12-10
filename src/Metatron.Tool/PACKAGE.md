# Metatron.Tool

**The `metatron` command: a read-only inspector for Metatron databases, encrypted ones included.**

```sh
dotnet tool install --global Metatron.Tool
metatron verify journal.db --password-env DB_KEY
```

- `inspect` lists events, filtered by stream or sequence.
- `stats` shows the file's size, event count and the bytes each stream takes.
- `export` writes the whole log as NDJSON.
- `verify` checks the file's structure, the tamper-evident hash chain and the head anchor.

It only reads, never writes or migrates, so it is safe to point at a live database. The four packages share one
version.

- Source, guides and runnable samples: https://github.com/Architekt909/Metatron
- MIT License.

_Pre-1.0 (`0.x`): the public API may still change between versions._
