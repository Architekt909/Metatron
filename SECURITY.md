# Security Policy

Metatron is an encrypted, tamper-evident event-sourcing foundation. It is not a security product: it has had no
third-party audit, it has no formal threat model, and it makes no claim of resistance to a determined attacker.
The README section [*What the cryptography does and does not give
you*](README.md#what-the-cryptography-does-and-does-not-give-you) sets out those limits. This page describes,
informally, what each layer protects, and gives a private way to report a problem. The design reasoning lives in
the architecture decision records (ADRs) in `docs/adr/` and in the specs in `docs/specs/`; this page links to them
rather than repeating them.

## Reporting a vulnerability

**Do not open a public issue for a security vulnerability.** Email the maintainer at
**metatron@architekt909.com** with a description, the affected version, and a reproduction if you have one. You
will get an acknowledgement. Please allow a reasonable time for a fix before you disclose anything publicly. There
is no bug bounty.

Supported versions: the project is before 1.0 (`0.x`), and only the **latest published `0.x`** gets fixes. Pin a
version, and upgrade to pick up security fixes.

## What is and is not protected (data at rest)

Metatron has two **independent** encryption layers:

1. **Whole-file encryption** (`Password`). SQLite3MultipleCiphers encrypts the **entire database file**: every
   column, every index, and the write-ahead log (WAL). The cipher is **pinned to ChaCha20-Poly1305**, not left to
   the library's default (ADR-0063). A file-backed store with **no** password fails closed unless you pass
   `AllowUnencryptedAtRest = true` (ADR-0035). This layer protects against someone who reads the **file** off the
   disk.
2. **Per-stream payload encryption and crypto-shredding** (`IKeyProvider` supplies the payload keys, ADR-0018).
   This encrypts only each event's **`Payload`**, under a key for its stream. Destroying that key
   ("crypto-shredding") makes the stream's payloads unrecoverable, **even to someone who holds the file
   `Password`**.

The key consequence: **only the `Payload` is confidential by itself.** Every other envelope field is stored in
plain text *inside* the database, so it is exposed if the `Password` layer is missing or broken. Those fields are
also written in plain text by `metatron export` and by NDJSON (newline-delimited JSON) traces, and they **survive
crypto-shredding**.

| Envelope field | Encrypted by the per-stream payload key? | Survives crypto-shredding? | Plain text in an NDJSON export? |
|---|---|---|---|
| `Payload` | **Yes** (when a payload key provider is configured) | No: it becomes the marker `{"metatron.shredded":true}` | No (a shredded payload exports as the marker) |
| `Id` | No | Yes | Yes |
| `Sequence` | No | Yes | Yes |
| `OccurredAt` (timestamp) | No | Yes | Yes |
| `StreamId` | No | Yes | Yes |
| `Kind` (event type) | No | Yes | Yes |
| `SchemaVersion` | No | Yes | Yes |
| `CorrelationId` | No | Yes | Yes |
| `CausationId` | No | Yes | Yes |
| `Metadata` | No | Yes | Yes |

> The whole-file `Password` layer still encrypts these fields **inside the file**. The table covers the
> per-stream payload layer, and what leaves the file (exports, traces) or outlives a shred. **Put anything
> sensitive in the `Payload`**, the one field that is encrypted per stream and can be shredded. Treat stream ids,
> kinds, timestamps, the causality graph and metadata as **not secret**. An export handed over under a subpoena,
> or a shredded stream, still reveals every stream id, event type, timestamp and cause-and-effect link.
> (The crypto-shredding boundary is in `docs/specs/metatron-crypto-shredding.md`.)

### Erasure under the GDPR (the EU General Data Protection Regulation)

Crypto-shredding is **defence in depth**, not a complete erasure mechanism by itself. The European Data Protection
Board's 2025 guidance holds that encrypted personal data is still personal data, and a shred destroys only the
**payload** key: the plain-text envelope fields above remain. Metatron has two erasure **mechanisms**. Your key
provider decides which applies, not a flag (ADR-0061). Neither is a compliance guarantee.

- **Local and self-contained (the default).** `Maintenance.ShredStreamKey(scope)` destroys the stream's wrapped
  key in the database. Copies (replicas, backups, WAL frames, snapshots taken before the shred) keep their own
  wrapped key and stay readable, so the operator must erase each copy. Combine it with `RewritePayload` (a hard
  overwrite), `Reclaim()` (which scrubs freed space), and the per-location erasure steps in the spec.
- **Propagating (opt-in).** With a **revocable** key provider (`IRevocableKeyProvider`: a `DelegateKeyProvider`
  over a key management service or vault, or an OS key-store provider), each scope's data key is wrapped a second
  time under an external key for that scope. `Maintenance.RevokeScopeKey(scope)` revokes the external key, which
  makes the scope unrecoverable in **every** copy at once. The limits: backups are then no longer self-contained,
  because they depend on an external key; and a revocation in one machine's OS key store does **not** follow the
  data to another machine (use a key management service or vault for that). The mechanism is named for what it
  does, revoke a key, never for a regulation.

The plain-text envelope fields (stream id, kind, timestamps, causality, metadata) survive **either** mechanism, so
put anything sensitive in the `Payload`. `docs/specs/metatron-crypto-shredding.md` lists where the data lives (the
live database, the WAL, checkpoints, replicas, archives, snapshots, process memory) and the operator's step for
each place. Metatron is not a compliance product: rigorous data-protection support is a goal, not a claim.
Contributions from people with that expertise are welcome.

## Tamper evidence: what the hash chain does and does not prove

The tamper-evident hash chain (ADR-0017) and its head anchor (ADR-0025) detect altered, deleted, or cut-off
rows. Their limits, also stated in the README and the ADRs:

- **Keyed (HMAC, a keyed hash; recommended).** Only a holder of the chain key can verify the chain. Someone
  without the key cannot edit, delete or cut off rows and recompute the chain and anchor so that the log still
  verifies, so a key holder who runs the check with the key catches the edit: `metatron verify --chain-key-env`
  exits `3`. The tool never answers a chain that does not recompute under the given key with "wrong key" or "run it
  without the key", because such a forgery looks exactly like that (ADR-0095). Stripping the chain from the rows fails
  the check the same way when the head anchor is present (0.49.0). Verifying does not need the payload
  key (ADR-0026), so you can give a verifier the chain key alone; that verifier can then also re-chain the log.
- **Unkeyed (SHA-256, the default when you pass no chain key).** Anyone can verify it. It catches corruption and
  any edit made without recomputing the chain, but a writer who can edit rows can recompute it.
- The chain is **symmetric**, so it proves **integrity, not authorship**. A key holder can rewrite the history,
  re-chain it and re-anchor it, and the result still verifies. It is **not anti-cheat for data a client holds**:
  a local player holds the key. Public proof of authenticity needs an outside anchor (for example, publishing the
  head anchor somewhere public) or signatures, which belong in the application (ADR-0026).

## Supply chain

Encrypted storage uses `SQLite3MC.PCLRaw.bundle` **2.3.3**: SQLite3MultipleCiphers 2.3.3 on SQLite **3.53.0**,
the maintained, free, MIT-licensed binding from the SQLite3MultipleCiphers project (ADR-0063 moved to it from the
deprecated `SQLitePCLRaw.bundle_e_sqlite3mc` 2.1.11). It tracks current SQLite. It also scrubs its cipher data
structures when it frees them (SQLite3MultipleCiphers issue 230), which complements Metatron's own zeroing of key
material on dispose (ADR-0038). As a further layer, Metatron sets `PRAGMA memory_security=1` on every connection,
which asks SQLite3MultipleCiphers to scrub heap memory before freeing it. That works only in a build of
SQLite3MultipleCiphers compiled with secure-memory support; version 2.3.3 accepts the pragma but gives no way to
confirm at run time that it took effect. For busy encrypted stores, see the keep-pooling advice under *Known
issues & limitations* in the README.
