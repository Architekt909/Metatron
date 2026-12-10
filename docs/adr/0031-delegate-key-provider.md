# ADR-0031 - Metatron: a delegate-backed key provider for bring-your-own key sources

**Status:** Accepted
**Date:** 2026-06-16
**Builds on:** ADR-0001 (keys never enter the log/trace), ADR-0014 (cross-platform key providers; fail closed,
never silently degrade). Last of the cloud/ephemeral-durability feature set (ADR-0028 journaling, ADR-0029
replication, ADR-0030 replication health, ADR-0031 this).

## Context
The shipped `IKeyProvider` implementations are each bound to one OS keystore - `DpapiKeyProvider` (Windows),
`MacKeychainKeyProvider` (macOS), `LibsecretKeyProvider` (Linux) - or the honestly-named insecure fallback
`UnprotectedFileKeyProvider`. A cloud or headless-container consumer frequently has **no OS keystore at all**, but
**already holds the key bytes** - injected from Azure Key Vault, AWS Secrets Manager, an environment variable, a
KMS, or an HSM. Today, adapting "here are the bytes" to Metatron means authoring an entire `IKeyProvider` class
for what is really a one-line function. The driving case is [internal project] on Azure Linux App Service: the platform
injects the secret as configuration; there is no Keychain/Secret Service to reach.

## Decision
Ship **`DelegateKeyProvider(Func<string, int, byte[]> resolve)`** in `Metatron.Sqlite`, beside the other
providers. It adapts any `(name, sizeInBytes) → byte[]` function to `IKeyProvider`:
- **It validates its inputs and the delegate's output.** A null delegate is rejected at construction; a null or
  empty `name` and a non-positive `sizeInBytes` are rejected per call; and if the delegate returns `null` or an
  array whose length is not the requested size, that becomes a **loud, actionable `InvalidOperationException`**
  (naming the key, the bytes returned, and the bytes required) rather than a silently mis-sized key.
- **The delegate's own exceptions propagate unwrapped.** If the resolver cannot produce the key (vault
  unreachable, secret missing), it should throw - and that exception is the most actionable message, so Metatron
  does not catch or reinterpret it. This is how a consumer **fails closed**.
- **The returned array is handed back as-is** (no defensive copy) - the secret is not duplicated in memory beyond
  what the delegate already holds, and the key never enters the event log or the diagnostic trace (ADR-0001).
- **Two responsibilities stay with the caller**, documented on the type, because only the caller's backing store
  can honor them: (1) **determinism per name** - the same `name` must resolve to the same key for the life of the
  log (the chain/encryption keys are not rotated by re-fetching; a different key bricks decryption and breaks the
  tamper-evident chain); (2) **fail closed** - throw rather than substitute when the key is unavailable.

This lives in the **adapter** (`Metatron.Sqlite`), not the core: the core's `IKeyProvider` port is unchanged.

## Invariants / consequences kept by the tests
- **Runs on every OS** - no platform guard, unlike the OS-keystore providers. It is the cross-platform escape
  hatch they cannot be.
- **Honors the full `IKeyProvider` contract** - asserted in `KeyProviderContractTests` by wrapping the file
  provider's method group, so it satisfies even the durability-across-instances clause (the bytes come from the
  durable store the delegate reads).
- **The unhappy paths fail loud** - null delegate, null/empty name, non-positive size, and a delegate that
  returns null or the wrong number of bytes each throw the documented, actionable exception (the engineering
  floor: test the failure modes, not just the happy path).
- **It backs a real encrypted store end to end** - a `DelegateKeyProvider` over an in-memory secret supplies both
  the chain HMAC key and the payload AES-GCM key for a `SqliteEventStore`; append → `VerifyIntegrity` round-trips.
- **Additive public API** - the `public-api-metatron-sqlite` approval golden was deliberately re-baselined; only
  the new type was added. Sample 19 demonstrates the cloud pattern (one env-injected master secret, per-purpose
  keys derived via HKDF) and is smoke-tested in the suite.
