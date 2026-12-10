# ADR-0040 - Metatron: the insecure key provider warns once at runtime through ILogSink

**Status:** Accepted
**Date:** 2026-06-17
**Builds on:** ADR-0014 (cross-platform key providers - `UnprotectedFileKeyProvider` is the documented
no-keystore fallback), ADR-0001 (the `ILogSink` diagnostic port; keys never enter the log). Release-hardening
cross-model audit finding **N-06**.

## Context
`UnprotectedFileKeyProvider` stores raw key bytes in plain files with no OS protection - insecure by design,
for containers/CI where no keystore (DPAPI / Keychain / libsecret) exists. Its only safeguard against
accidental production use was its **name**: a compile-time warning a developer can copy past without noticing.
There was no **runtime** signal when it was actually wired up, and `ILogSink` (the foundation's diagnostic
port) was not surfaced on this provider at all (N-06). An accidental production wiring left every encryption
key readable by anyone with directory access, silently.

## Decision
1. **Add an optional `ILogSink? logSink = null` constructor parameter** to `UnprotectedFileKeyProvider`. When
   supplied, the provider emits a **one-time** `LogLevel.Warning` the first time a key is read
   (`GetOrCreateKey`), naming the risk and pointing at the secure providers
   (`Dpapi`/`MacKeychain`/`Libsecret`). The signal fires at *use*, not construction (construction alone
   exposes nothing), and once (an `Interlocked` gate), so it is a single clear line in the logs rather than
   per-key noise.
2. **Default to silence (`null`) - no consumer break.** The parameter is optional and additive; existing
   callers (`new UnprotectedFileKeyProvider(dir)`) compile and behave exactly as before. The warning is
   opt-in by wiring a sink, consistent with how `SqliteDatabaseOptions.LogSink` already gates the
   network-filesystem WAL warning.
3. **The warning is best-effort diagnostics and never throws** - a diagnostic must not break key access (the
   provider still returns a real key whether or not the sink is wired or healthy).

## Honest scope
- This surfaces an accidental wiring; it does not *prevent* one (the provider remains usable by design for its
  intended no-keystore case). Prevention would change ADR-0014's deliberate fallback contract and is not in
  scope.
- The warning rides the existing `ILogSink` port, so it is visible only where a consumer wires a sink - the
  same reach as every other Metatron diagnostic. The class-name warning remains for the no-sink case.

## Executable proof
`tests/Metatron.Tests/UnprotectedFileKeyProviderTests.cs`: with a captured `InMemoryLogSink`, asserts no
entry on construction, exactly one `Warning` (naming `UnprotectedFileKeyProvider` / `insecure` /
`DpapiKeyProvider`) on first key use, and no re-warn across further key reads; and that with no sink the
provider is silent and unchanged (real 32-byte key, same name → same key).

## Consequences
- (+) An accidental production wiring of the insecure provider is now visible at runtime in the logs.
- (+) Purely additive: no break for existing consumers; the public-API golden gains one optional-parameter
  line.
- (−) The signal only reaches consumers who wire an `ILogSink` (acceptable - that is the foundation's
  diagnostic contract; the loud class name covers the rest).

**Versioning:** additive public API (a new optional constructor parameter) - the `Metatron.Sqlite` public-API
golden was deliberately re-baselined (one added line: the `(string directory, ILogSink? logSink = null)`
overload). Ships in the next release-hardening minor bump.
