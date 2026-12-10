# ADR-0092 - "in-memory" means exactly what SQLite opens as memory

**Status:** Accepted
**Date:** 2026-09-27
**Supersedes (in part):** ADR-0035 decision 3 (the in-memory exemption), for its list of exempt forms only. The rest of
ADR-0035 (fail closed, the explicit opt-in, the empty-password rule, proof that encryption engaged) stands in full.
ADR-0035 receives a dated pointer to this record instead of an edit.

## Context

ADR-0035 exempts an in-memory database from the encryption-at-rest guard, because nothing persists and so nothing is
at rest to expose. It listed the exempt forms as `:memory:`, `file::memory:` and `:memory:?cache=shared`, on the
belief that Microsoft.Data.Sqlite maps all three to an in-memory backing.

That belief was wrong for the third form, and the matcher built on it was wider still. Measured on Windows during the
pre-release quality sweep (GitHub #85): SQLite opens `:memory:?cache=shared`, `:MEMORY:`, `FILE::memory:`,
`file::MEMORY:` and `file::memory:extra` as **files on disk**, and `SqliteConnectionFactory.IsInMemory` accepted all
five. A consumer who spelled a shared in-memory cache the bare way got an unencrypted database file while the library
believed nothing was at rest.

Separately, the store compared data sources against the exact string `":memory:"` in three places while the factory
used its own wider rule, so a `file::memory:` store passed the factory and then failed every read with "no such
table": the store routed reads to fresh connections, each of which opened a new, empty in-memory database.

## Decision

1. **A data source is in-memory only if SQLite itself opens it as memory**: exactly `:memory:`, or the URI form
   `file::memory:` optionally followed by a `?query` (the documented way to ask for a shared cache:
   `file::memory:?cache=shared`). Matching is exact and case-sensitive, because SQLite's own is.
2. **Everything else is a file** and goes through the encryption-at-rest guard, including every spelling listed
   above. A caller who used one of them without a password now gets ADR-0035's refusal, naming the remedy.
3. **The store and the factory share one definition.** There is one predicate, and every place that needs to know
   whether a data source is in-memory calls it.

## Consequences

- **A behaviour change, deliberately.** Code that opened `:memory:?cache=shared` (or a case variant) without a
  password used to get a plaintext file silently; it now gets the refusal. The fix on the caller's side is to spell
  a shared cache as `file::memory:?cache=shared`, which SQLite honours. Released as a minor version on the 0.x line.
- `EncryptionFailClosedTests` pinned the old list; its shared-cache case now uses the URI spelling.
  `InMemoryDataSourceTests` pins both halves: every spelling SQLite treats as a file is refused unencrypted, and a
  `file::memory:` store reads back what it appended.
- Proving that no plaintext file appears on disk is platform-sensitive, so that half runs on the Linux peer at push
  as well as on Windows.

## Alternatives considered

- **Keep the exemption and document the bare spelling as unsupported.** Rejected: the guard exists so a mistake fails
  closed. Documenting a fail-open spelling would leave the mistake silent.
- **Normalise case before matching.** Rejected: SQLite does not, so `:MEMORY:` really is a file. Matching more
  leniently than SQLite is exactly the gap this record closes.
