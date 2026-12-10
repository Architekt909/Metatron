# ADR-0038 - Metatron: zero key material in memory on dispose

**Status:** Accepted (its dispose contract, that Dispose must not race an in-flight read, is superseded by ADR-0088: Dispose now drains in-flight reads before zeroing)
**Date:** 2026-06-16
**Builds on:** ADR-0017 (the chain HMAC key), ADR-0018 (the payload master key + per-stream data keys), and
ADR-0014/0031 (the `IKeyProvider` port). Release-hardening security pass (cross-model audit finding **M-33**,
round-0 H3).

## Context
The store held its plaintext cryptographic key material - the chain HMAC key (`_chainKey`), the payload master
key (`_payloadMasterKey`), and the cached unwrapped per-stream data keys (`_dataKeys`) - as plain `byte[]` for
the **whole process lifetime**, never cleared. Those CSPRNG secrets sit in the GC heap where a process dump or
a page-file swap can recover them long after they are needed (M-33). Best practice for a secrets-handling
component is to overwrite key bytes with zeros (`CryptographicOperations.ZeroMemory`) once their lifetime ends.

The subtlety the owner flagged - *don't zero a key still in use* - is real in two ways: a concurrent read
could be mid-decrypt, and (less obvious) the `IKeyProvider` may **own and reuse** the array it returned. The
in-memory test provider, for instance, caches and returns the **same array by reference**, so zeroing it would
wipe the key for any *other* store that shares the provider.

## Decision
1. **Clone provider keys into store-owned arrays.** At construction the store takes a defensive `Clone()` of
   the chain key and the payload master key from the provider, and holds the clones. So the array the store
   later zeros is its OWN copy - the provider's array is never mutated and stays valid for another store. The
   per-stream data keys in `_dataKeys` are already store-minted (fresh CSPRNG, or a fresh array from
   `PayloadCrypto.Decrypt`), so they are store-owned and need no clone.
2. **Zero all key material in `Dispose`.** After the writer connection is closed and the pool cleared, the
   store overwrites `_chainKey`, `_payloadMasterKey`, and every cached unwrapped data key with
   `CryptographicOperations.ZeroMemory`, then clears the data-key cache (under `_keyGate`, matching every other
   access to it). Safe by the dispose contract: `Dispose` must not race an in-flight read on another thread
   (use-after-dispose is documented to throw), so no live decrypt holds one of these arrays. Idempotent: a
   second `Dispose` short-circuits before re-zeroing.

## Scope / honest limits
- **Zeroing happens at dispose**, not at the moment each key's *last use* - the keys are needed for the store's
  whole life (every append chains, every encrypted read unwraps), so dispose is their natural end of life.
  Zeroing a per-stream data key earlier (e.g. on `ShredScope`) is intentionally NOT done here because a
  concurrent reader may hold that reference - that live-key-cache race is a separate finding (M-32).
- **The connection-string password remains an immutable, possibly-interned `string`** that cannot be wiped in
  place. FOLLOW-UP (AI-suggested enhancement, out of scope): build the connection string per open from the
  password and discard it, so it is not retained for the store lifetime.
- **In-process observability:** the zeroing of the store's PRIVATE key copy has no black-box observable (by
  design - the provider's array is untouched), so the test witnesses it white-box via reflection on the
  internal field. The provider-array-untouched half IS observable and is asserted directly.

## Executable proof
`tests/Metatron.Tests/KeyZeroingTests.cs`: after a normal round-trip + `Dispose`, the store's private
`_chainKey` / `_payloadMasterKey` copies are all-zero (reflection), while the provider's array is unchanged
(so it can still serve the key to another store); the store's copy is a DIFFERENT array than the provider's
(cloned, not aliased); the data-key cache is cleared on dispose yet the persisted wrapped key survives (a
re-open still reads the payload - we zeroed the in-memory cache, not the stored key); and a double `Dispose`
does not throw. Proven RED (keys stay non-zero with the zeroing disabled) → GREEN.

## Consequences
- (+) Plaintext key bytes do not linger in the heap for the process lifetime - a dump/swap taken after dispose
  cannot recover them.
- (+) Cloning makes the store the sole owner of the bytes it zeros, so disposing one store never breaks another
  that shares an `IKeyProvider`.
- (−) One extra small allocation per key at construction (the clone) - negligible, off the hot path.
- (−) Pre-dispose, the keys still live in the heap (unavoidable - they are in active use); the connection-string
  password is not yet wiped (follow-up).

**Versioning:** internal behavior only - no public API surface change (the public-API golden is unchanged).
Ships in the next release-hardening minor bump.
