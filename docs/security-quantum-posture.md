# Security - quantum posture

> How Metatron's cryptography holds up against quantum attacks. Facts only. The WHY of each construction
> lives in its ADR/spec: key providers ([ADR-0014](adr/0014-cross-platform-key-providers.md)), the
> tamper-evident chain ([ADR-0017](adr/0017-tamper-evident-hash-chain.md)), crypto-shredding
> ([ADR-0018](adr/0018-crypto-shredding-per-stream-keys.md)).

Metatron's at-rest confidentiality and its integrity cryptography are **entirely symmetric**. That is why
the **primitives** are quantum-resilient. It is a statement about the primitives only, not about the system
around them: see *What this does not cover* below.

## What Metatron does not use

Metatron uses **no asymmetric cryptography**: no public-key key exchange, no certificates, no TLS or other
transit cryptography, no digital signatures. **Shor's algorithm** - the quantum algorithm that breaks
cryptography outright - applies to asymmetric primitives (RSA, Diffie–Hellman, elliptic-curve). Metatron
has none of them, so Shor has nothing to attack here. (Metatron is an embedded, in-process library with no
network surface - ADR-0001.)

## The three symmetric constructions

| Layer | Construction | Key |
| --- | --- | --- |
| Whole-file encryption at rest | **ChaCha20-Poly1305** (pinned explicitly via the `cipher` URI param - ADR-0063) | 256-bit |
| Per-stream payload encryption (crypto-shredding, ADR-0018) | **AES-256-GCM** | 256-bit |
| Tamper-evident chain (ADR-0017) | **HMAC-SHA256** | 256-bit keyed MAC |

**VERIFIED.** The whole-file cipher is `chacha20`, **pinned explicitly** (ADR-0063): Metatron opens an
encrypted store with a SQLite filename URI carrying `?cipher=chacha20` (the `cipher` parameter is applied
before keying), so the at-rest cipher cannot silently change with a future bundle default. Confirmed by
querying a live keyed database - `PRAGMA cipher` and `sqlite3mc_config('cipher')` both return `chacha20`
(`sqlite3mc_version()` = `SQLite3 Multiple Ciphers 2.3.3`, on `SQLite3MC.PCLRaw.bundle` 2.3.3 / SQLite
3.53.0), and a cipher-pin test asserts it on every build. ChaCha20-Poly1305 is a 256-bit AEAD stream
cipher. The payload AES-256-GCM scheme and the HMAC-SHA256 chain are specified in
[crypto-shredding](specs/metatron-crypto-shredding.md) and [hash-chain](specs/metatron-hash-chain.md).

## The quantum impact: Grover, not Shor

Against symmetric ciphers the relevant quantum attack is **Grover's algorithm**, a generic key search that
gives a quadratic speedup - effectively **halving** a key's strength. A 256-bit symmetric key therefore
retains **~128-bit security** against a quantum adversary. Current **NIST post-quantum guidance treats
128-bit security as adequate**, and recommends AES-256 precisely because its post-Grover strength stays at
that level; ChaCha20-Poly1305 (256-bit key) sits in the same place. HMAC-SHA256's security rests on its
keyed pseudo-random-function property, not on SHA-256 collision resistance, so the Brassard–Høyer–Tapp
collision speedup does not weaken it as a message-authentication code; Grover against a SHA-256 preimage
still leaves ~128-bit work.

## What this does not cover

The analysis above is about the strength of the primitives, given a random 256-bit key held safely. A
quantum computer is not the easiest way in, and these limits apply whatever the attacker's hardware:

- **The key's entropy.** The figures assume a random 256-bit key, which is what the key providers create. A
  `Password` that a person chose is only as strong as that person's choice.
- **Where the key is stored.** With `UnprotectedFileKeyProvider`, the key is a plain file, normally on the
  same disk as the database. With an OS key store, the key is as safe as the user's login. No cipher strength
  helps once the key is read.
- **The unkeyed chain.** Without a chain key, the chain is plain SHA-256. It catches corruption and any edit made without recomputing the chain,
  but not a deliberate edit: anyone who can edit rows can recompute it.
- **What is never encrypted.** Envelope fields (stream id, kind, timestamps, causality, metadata) are not
  encrypted per stream, and exports and cold archives are plaintext. See `SECURITY.md`.
- **The implementation.** Side channels, memory handling and misuse are outside this analysis. The project
  has had no third-party audit (see the README section *What the cryptography does and does not give you*).

## Bottom line

Metatron's confidentiality (ChaCha20-Poly1305 at the file level, AES-256-GCM per payload) and its integrity
(HMAC-SHA256) all rest on 256-bit symmetric primitives, with no asymmetric component anywhere. Under known
quantum algorithms that leaves roughly 128-bit security - the level NIST currently treats as adequate - and
nothing for Shor's algorithm to break. The primitives need no change to stay quantum-resilient. That says
nothing about the limits in the section above, which apply today, quantum or not.
