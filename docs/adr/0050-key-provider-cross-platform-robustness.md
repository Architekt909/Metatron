# ADR-0050 - Metatron: key-provider cross-platform robustness (refines ADR-0014)

**Status:** Accepted
**Date:** 2026-06-17
**Refines:** ADR-0014 (cross-platform key providers). Two small portability fixes to the OS-keystore
providers; no public API signature change. Release-hardening cross-model audit findings **N-18** and **N-19**.

## Context
The three OS-keystore key providers each target one platform: `DpapiKeyProvider` (Windows, DPAPI),
`MacKeychainKeyProvider` (macOS, Keychain), `LibsecretKeyProvider` (Linux, Secret Service).

- **N-18:** `MacKeychainKeyProvider` and `LibsecretKeyProvider` throw `PlatformNotSupportedException` in their
  constructor when run off-platform, failing loud and early. `DpapiKeyProvider` did NOT - it carried only the
  `[SupportedOSPlatform("windows")]` analyzer attribute (a compile-time hint), so constructing it off-Windows
  succeeded and then threw deep inside DPAPI at the first key access - inconsistent with its peers and a worse
  failure surface (the error appears far from the misconfiguration).
- **N-19:** `LibsecretKeyProvider` hard-coded the native sonames `libsecret-1.so.0` / `libglib-2.0.so.0`. A
  distro shipping the next ABI version (`libsecret-1.so.1`) or only the unversioned dev symlink
  (`libsecret-1.so`) would fail with `DllNotFoundException` even when libsecret is installed.

## Decision
1. **`DpapiKeyProvider` throws `PlatformNotSupportedException` at construction off Windows** (N-18), matching
   its peers: `if (!OperatingSystem.IsWindows()) throw …`. Fail loud and early, not deep and late.

2. **`LibsecretKeyProvider` resolves native libraries through an ordered soname candidate list** (N-19):
   `libsecret-1.so.0` → `libsecret-1.so.1` → `libsecret-1.so`, and the matching `libglib-2.0` set. A
   `DllImportResolver` registered on the assembly (once, from the class static constructor, gated on
   `OperatingSystem.IsLinux()`) maps the canonical `[LibraryImport]` name to the first candidate that loads via
   `NativeLibrary.TryLoad`. The directly-loaded glib handle (used for `g_str_hash`/`g_str_equal`) uses the same
   candidate fallback explicitly. The resolver registration is deliberately kept OUT of the nested `Native`
   class so registering it does not force `Native`'s static init - which eagerly loads glib and would throw on
   a box with no glib (e.g. Windows); `Native` is still touched only after the instance ctor's Linux guard.

## Honest scope
- N-18 is a behavior change on the `0.x` line: constructing `DpapiKeyProvider` off Windows now throws at the
  ctor rather than at first use. Both are failures; this one is earlier and clearer. The
  `[SupportedOSPlatform("windows")]` attribute already told well-behaved callers not to do this.
- N-19 widens which distros load libsecret; it does not change behavior where the `.so.0` soname was already
  present. The fix cannot be exercised on the Windows CI box (libsecret/glib are absent), so its proof is the
  off-Windows guard test plus the unchanged Linux happy-path/fail-closed suite (which runs on the Linux LAN
  box per ADR-0014's verification posture).

## Executable proof
- `tests/Metatron.Tests/KeyProviderContractTests.cs` →
  `Os_keystore_providers_refuse_to_construct_on_the_wrong_platform` now also asserts
  `new DpapiKeyProvider(...)` throws `PlatformNotSupportedException` off Windows, alongside the existing
  Keychain/Secret-Service off-platform assertions (CA1416 suppressed there because constructing on the wrong
  platform is the whole point).
- The existing `DpapiKeyProviderTests` on-Windows happy path, and the Linux libsecret happy-path +
  `Libsecret_fails_closed_without_a_secret_service` suite, stay green (the soname fallback is transparent when
  `.so.0` is present).

## Consequences
- (+) All three OS-keystore providers now fail loud and early off-platform - one consistent, debuggable
  contract.
- (+) `LibsecretKeyProvider` loads on more Linux distributions (newer ABI / dev-symlink-only) without
  configuration.
- (+) No public API signature change; the public-API goldens are unchanged.
- (−) `DpapiKeyProvider` off Windows now throws at construction (corrective - it was unusable there anyway).
- (−) One assembly `DllImportResolver` is registered on Linux; Metatron.Sqlite registers no other resolver
  (SQLitePCLRaw registers on its own assembly), so there is no conflict.

**Versioning:** behavior change, no public surface change → patch bump on the next release-hardening publish
(deferred to the owner's batch publish; this commit does not bump or publish).
