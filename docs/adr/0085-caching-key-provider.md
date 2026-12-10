# ADR-0085 - Metatron: public `CachingKeyProvider` decorator

**Status:** Accepted
**Date:** 2026-07-17
**Builds on:** ADR-0083 (public key-provider selector - this completes that consolidation), ADR-0014
(cross-platform key providers), ADR-0038 (zero key material on dispose), ADR-0061 / `IRevocableKeyProvider`
(propagating crypto-erasure), ADR-0067 (the `DataKeyCache` clone-on-handout + zeroing precedent), ADR-0076
(`ScopedKeyProvider` - the full-surface decorator precedent).

## Context
ADR-0083 promoted the OS key-provider **selector** into Metatron but left one hand-rolled piece out: a caching
decorator. Every OS-native provider (DPAPI / Keychain / libsecret) hits the OS keystore on each
`GetOrCreateKey` - an unlock, and on some platforms a prompt - so a process that opens many Books sharing a key,
or reopens one repeatedly, pays that round-trip every time. [internal project] hand-rolled a `CachingKeyProvider` for exactly
this, and its own note flagged it as interim foundation work; Metatron shipped none public. Three copies of the
KIND (OS selection) were folded once in ADR-0083; the caching decorator is the last victim of the same
duplication.

## Decision
Add a public `Metatron.Sqlite.CachingKeyProvider` - an `IKeyProvider` decorator that memoizes each key by name so
the inner provider (typically the ADR-0083 selector's result) is consulted once per name for the life of the
instance. It is a faithful, security-correct decorator, not a naive dictionary:
- **Clone-on-handout** (the ADR-0067 `DataKeyCache` invariant): the cached array is the SOLE zeroable copy; every
  `GetOrCreateKey` returns a fresh clone, so a caller zeroing its key never corrupts the cache, and `Dispose`
  scrubs the cached masters with `CryptographicOperations.ZeroMemory` (ADR-0038).
- **A failed unlock is NOT cached**: a miss serializes on one gate (a name unlocks the keystore exactly once,
  even under concurrent opens) and an inner exception is not stored, so a transient keystore error
  (locked/unreachable) is retried on the next call rather than poisoned into a permanent failure.
- **Full-surface forwarding** (the `ScopedKeyProvider` precedent): it implements `IRevocableKeyProvider`, so
  wrapping a revocable provider in a cache does not silently hide revocation from the store's runtime gate.
  `CanRevoke` reflects the inner provider; `RevokeKey` invalidates and zeros the cached copy BEFORE forwarding
  the destroy, so a revoked key can never be handed out again.
- **Ownership transfer**: `Dispose` disposes the inner provider when it is `IDisposable` (the libsecret provider
  owns a native handle), so a consumer constructs `new CachingKeyProvider(KeyProviderSelector.Select(...))`, hands
  it to the store, and disposes one object.

**Versioning:** additive → minor bump on landing.

## Consequences
- (+) [internal project] and [internal project] delete their hand-rolled caching decorators; the OS keystore unlocks once per key name
  instead of per store-open, with the security invariants (zeroing, fail-closed, faithful revocation) written and
  tested once.
- (+) Composes with `ScopedKeyProvider` and the selector; opt-in and additive - an unwrapped provider is
  byte-for-byte unchanged. Disposal reaches only a directly-wrapped `IDisposable` inner and does not chain
  through the non-disposable `ScopedKeyProvider`, so a consumer keeps a reference to the cache (the `IDisposable`
  in the chain) and disposes it - documented on the type.
- **Security-correctness (reviewed):** a cache HIT fails closed exactly as the unwrapped provider does (it
  validates name/size and refuses a wrong-length key via `KeyMaterial.RequireLength`), and `RevokeKey` invalidates
  and forwards the destroy entirely UNDER the cache gate, so a concurrent open can never re-resolve and re-cache a
  key between its invalidation and its destruction (the revoked-key-resurrection race).
- (−) The cache holds key material in memory for the instance's life (scrubbed on dispose, ADR-0038); a consumer
  with runtime key rotation must revoke THROUGH the cache - which invalidates the entry - rather than behind its
  back, or the cache would serve a stale key.
- Scope: caching only. It adds no policy and no capability beyond memoization plus faithful forwarding of the
  existing `IKeyProvider` / `IRevocableKeyProvider` surface.
