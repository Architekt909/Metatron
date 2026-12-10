# Metatron.Sqlite

**The encrypted SQLite storage adapter for the Metatron event-sourcing foundation (.NET 10).**

A thread-safe, WAL-mode SQLite event store with whole-file encryption at rest
(SQLite3MultipleCiphers, ChaCha20-Poly1305), schema migrations, snapshot/checkpoint stores, the
guarded maintenance door (compaction, snapshot-then-truncate, cold-archive, crypto-shredding),
OS-backed key providers (Windows DPAPI / macOS Keychain / Linux libsecret, with a flagged file
fallback) plus an opt-in `ScopedKeyProvider` that namespaces key names by a caller-supplied scope
for project isolation, transparent zstd payload compression, and the consumer extension-load hook.

Requires the **Metatron** core package. One of four packages versioned in lockstep.

- Repository, design docs, and a runnable quickstart: https://github.com/Architekt909/Metatron
- MIT License.

_Pre-1.0 (`0.x`): the public API may shift between versions as it settles. See the repository for how to reference it._
