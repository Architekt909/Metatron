# Metatron.Sqlite

**The encrypted event store for Metatron: one encrypted SQLite file inside your process, no server.**

- The whole file is encrypted at rest (ChaCha20-Poly1305, through SQLite3MultipleCiphers).
- Keys come from your operating system's key store: Windows DPAPI, the macOS Keychain or the Linux Secret Service.
- A tamper-evident hash chain shows whether the log was changed.
- Crypto-shredding makes one stream's data unreadable by destroying its key.
- Snapshots, payload compression, backups and live replication to a folder or your own storage.

Needs the **Metatron** core package. The four packages share one version.

- Source, guides and runnable samples: https://github.com/Architekt909/Metatron
- MIT License.

_Pre-1.0 (`0.x`): the public API may still change between versions._
