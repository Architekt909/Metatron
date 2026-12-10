# ADR-0083 - Metatron: public cross-platform key-provider selector

**Status:** Accepted
**Date:** 2026-07-17
**Builds on:** ADR-0014 (cross-platform key providers), ADR-0040 (insecure provider warns),
ADR-0050 (cross-platform provider robustness), ADR-0001 (`IKeyProvider` port; keys never enter the log).

## Context
ADR-0014 shipped the three OS-native `IKeyProvider` implementations (DPAPI / Keychain / libsecret) plus
the explicitly-insecure `UnprotectedFileKeyProvider` - but NOT the policy that PICKS one for the current
OS. So every consumer hand-rolled the identical selection: a fail-closed `OperatingSystem` switch, an
env-driven `"unprotected"` posture override for headless/CI, per-consumer keystore namespacing, the
`OperatingSystem.IsX()` guards the platform-compatibility analyzer (CA1416) and each provider's own
`[SupportedOSPlatform]` ctor guard (ADR-0050) require, and a secret-free "which did I pick" describe.

This logic now lives in at least three places - [internal project]'s `Book.ResolveKeyProvider`, [internal project]'s
`KeyProviderSelector` (whose own XML doc flags it as interim duplicated foundation work awaiting this
change), and Metatron's own GameKit sample. Three independent copies of a fail-closed *security* switch
is the "one KIND with several victims" signal: a bug fixed in one (a posture matched too loosely, a
missing platform guard, an accidental scope-wrap that rewrites the key name and orphans a live store)
does not reach the others.

## Decision
Promote the selector to Metatron's public API, in **`Metatron.Sqlite`** (where the providers live):

- `KeyProviderSelector.Select(KeyProviderSelectorOptions)` returns the OS-native provider, or the
  `UnprotectedFileKeyProvider` when `Posture` equals the exact token `"unprotected"` (trimmed,
  case-insensitive). **Fail-closed:** an unknown OS throws `PlatformNotSupportedException` rather than
  silently downgrading; only the explicit token opts into the insecure store.
- `KeyProviderSelector.Describe(options)` returns a one-line, secret-free summary for startup diagnostics.
- `KeyProviderSelectorOptions` carries the key `directory` (file providers), an optional per-consumer
  macOS Keychain **service** and Linux Secret Service **schema** (so several consumers on one machine do
  not collide on the shared keystore; null falls back to the provider default name), the `posture` (the
  consumer reads its OWN env var and passes the value - Metatron does not hardcode a consumer's var
  name), and an optional `ILogSink` so the unprotected provider's one-time warning (ADR-0040) can surface.

No `ScopedKeyProvider` wrap is imposed - a consumer that wants project-isolation scoping (ADR-0076) wraps
the returned provider itself, keeping raw key names intact for existing stores.

**Versioning:** additive → minor bump on landing.

## Consequences
- (+) The OS-selection policy has ONE home; [internal project], [internal project], and the GameKit sample can delete their copies
  and call the shared API, so a future fix (or a new OS) lands once for everyone.
- (+) Fail-closed behavior and the exact-token posture match are now covered by Metatron's own tests,
  including the Windows invariant that the selector derives the byte-identical DPAPI key a direct provider
  would (a live store's decryptability depends on it).
- (+) The foundation stays domain-agnostic: it never couples to a consumer's env var name - the consumer
  reads it and passes the posture value.
- (−) Consumers must pass a distinct Keychain service / Secret Service schema to avoid collision on a
  shared keystore; the option defaults to the provider default names and the caveat is documented on the
  options type.
- (−) The returned provider may be `IDisposable` (Linux libsecret owns a native handle); callers own its
  disposal - documented on `Select`.
