# ADR-0014 - Metatron: cross-platform key providers

**Status:** Accepted
**Date:** 2026-06-11
**Builds on:** ADR-0001 (keys never enter the log; `IKeyProvider` port), ADR-0003 (packaging).
Roadmap Tier 2 #7.

## Context
Encryption-at-rest is one of Metatron's three headline differentiators, and today it only works
on Windows: the sole `IKeyProvider` implementation is `DpapiKeyProvider` (Windows Data Protection
API). The DPAPI doc itself marks macOS Keychain / Linux libsecret as deferred. For the current
all-Windows consumer fleet that was the right v1 cut; for an open-source release it is the single
biggest blocker in the code - a macOS or Linux developer cannot use Metatron's encryption at all,
and "encrypted SQLite event store (Windows only)" undercuts the positioning sentence.

## Decision
Ship `IKeyProvider` implementations for all three desktop platforms, same contract as DPAPI
(mint a fresh CSPRNG key on first request per name, return the same key thereafter, key material
never written to disk in the clear, never enters the log):
- **macOS**: Keychain-backed provider.
- **Linux**: Secret Service (libsecret)–backed provider.
- **Explicitly-named insecure fallback** (e.g. environment/file-passphrase–derived) for
  containers/CI where no OS keystore exists - its name and XML docs state the trade-off loudly;
  it must be impossible to pick by accident.
Packaging (inside `Metatron.Sqlite` vs. a separate package to keep vendor deps contained) and the
exact OS APIs/P/Invoke-vs-package choices are verified against current official docs at spec time
(hard rule: no guessed APIs). `InMemoryKeyProvider` remains the test double.

**Versioning:** additive → minor bump on landing.

## Consequences
- (+) The encryption headline becomes true on every desktop platform; the biggest open-source
  blocker disappears.
- (+) Existing consumers are untouched (DPAPI remains the Windows provider).
- (−) Each OS keystore has its own failure modes (locked keychains, missing secret service on
  headless Linux); fail-closed behavior must be specified and tested per provider.
- (−) L3 integration tests for non-Windows providers can't run on the Windows dev box; the testing
  story for them (CI matrix or documented manual verification) is decided at spec time and is
  entangled with the public-CI owner decision (roadmap gate #3).
