# ADR-0027 - Metatron: trim- and NativeAOT-safety, proven by execution (M-TEST-trimsafety)

**Status:** Accepted
**Date:** 2026-06-15
**Builds on:** ADR-0001 (payload opacity - consumer event types are runtime-open, so the payload serialization
seam is reflective by contract), ADR-0003 (the four-package layout; `Metatron.Sqlite` carries the native SQLite
vendor stack), ADR-0016 (adoption surface - a consumer ships Metatron inside its own binary), ADR-0007 (the
SQLite substrate / `e_sqlite3mc` native bundle).
**Supersedes no decision.** It pins a verification posture and corrects an earlier in-code assumption that
"AOT is not a v1 target."

## Context
Consumers want to ship Metatron inside a **trimmed and/or NativeAOT single-file** binary - small, fast-starting,
no .NET runtime required on the box (the headline deployment shape for a cloud service like [internal project] or a CLI
like [internal project]). Two things made that uncertain:

- **A native dependency.** `Metatron.Sqlite` rides `SQLitePCLRaw.bundle_e_sqlite3mc`, which carries a **native**
  SQLCipher library. The common caution is that an embedded native SQLite is a NativeAOT blocker (static-link /
  `DllNotFoundException`).
- **A reflective seam.** Payloads are (de)serialized for consumer event types that are **runtime-open by
  contract** (ADR-0001), so Metatron cannot source-generate them; that path is inherently reflective.

It is essential to separate two different things that both wear the "trim/AOT" label:

1. **The analyzers** (`IL2xxx`/`IL3xxx`) - a *static* read of code for unsafe reflection/dynamic-code patterns.
2. **`VerifyReferenceTrimCompatibility` / `IL2125`** - a *metadata-attestation* check: "did each referenced
   assembly's author stamp `[AssemblyMetadata("IsTrimmable","True")]`?" This says **nothing** about whether the
   dependency is actually trim-safe; only whether it self-certified.

Trimming already *functioned* for consumers (a real trimmed [internal project] CLI ran correctly) - what was missing was
**formal verification and an AOT proof**. This ADR records how that proof is established and, crucially, **what
kind of proof it is**.

## Decision - verify trim/AOT safety BY EXECUTION; self-attest what we own; do not chase a vendor metadata flag

1. **Metatron self-attests.** The core (`Metatron`) sets `IsTrimmable` + `EnableTrimAnalyzer` + `IsAotCompatible`;
   the adapter (`Metatron.Sqlite`) sets `IsAotCompatible` (which the SDK expands to `IsTrimmable` +
   `EnableTrimAnalyzer` + the single-file/AOT analyzers, and emits the `IsTrimmable` assembly metadata) and now
   states `IsTrimmable`/`EnableTrimAnalyzer` explicitly for legibility. Both build clean under the analyzers in
   the strict `TreatWarningsAsErrors` profile.

2. **The framework's own surface is non-reflective.** Metatron's entire own JSON surface is one type -
   `EventEnvelope`, the NDJSON/replay line - serialized through a **source-generated** `JsonSerializerContext`
   (`MetatronJsonContext`). The **only** reflective seam is `EventSerializer`'s payload path, which carries
   `[RequiresUnreferencedCode]` + `[RequiresDynamicCode]` and is the **consumer's documented responsibility**:
   the consumer passes `JsonSerializerOptions` whose `TypeInfoResolver` is its own source-generated context
   covering every kind it registers, then suppresses the now-justified `IL2026`/`IL3050` at its own call site.
   That single, scoped, justified consumer suppression is the documented pattern - not a reference-trim
   suppression of Metatron's dependencies.

3. **The real verification is EXECUTION, on three OSes.** `tests/Metatron.TrimConsumer` is a real consumer that,
   when published **TRIMMED single-file** (`scripts/verify-trim.*`) AND **NativeAOT** (`scripts/verify-aot.*`),
   **runs** the full behavioral suite against an encrypted store: open → append every kind → replay/fold →
   `VerifyIntegrity` → decrypt-after-restart → unknown-kind round-trip (`RawUnknownEvent`) → crypto-shred. A
   non-zero exit, any `IL2xxx`/`IL3xxx`, or a runtime "type/library not found" fails the script. It is run on
   **win-x64, linux-x64, and osx-arm64** (`scripts/xplat-run.ps1 -Target trim|aot`). **The native `e_sqlite3mc`
   ships alongside the NativeAOT binary and loads via P/Invoke at runtime - it is NOT an AOT blocker.** Managed
   AOT compiles clean through native codegen.

4. **`VerifyReferenceTrimCompatibility` stays OFF (its default).** With it ON, the *only* diagnostics are
   `IL2125` for five third-party assemblies - `Microsoft.Data.Sqlite`, `SQLitePCLRaw.batteries_v2`,
   `SQLitePCLRaw.core`, `SQLitePCLRaw.provider.e_sqlite3mc`, `ZstdSharp` - none of which carries the `IsTrimmable`
   metadata stamp (the pinned `SQLitePCLRaw` 2.1.11 predates the convention). These are **attestation gaps in
   code we do not own**, not trim-safety defects: the running trimmed and NativeAOT binaries prove the surface
   Metatron uses is safe. The check walks the **transitive** closure, so a consumer that turns it on would have
   to add a **consumer-side `NoWarn IL2125`** - exactly the suppression the goal forbids - and Metatron cannot
   stamp a third party's compiled assembly. So forcing the flag on is theater (its only silencer is a global
   `NoWarn`, which also mutes the check for genuinely-new unmarked deps). The honest posture: **we test the
   vendor stack FOR the consumer, by execution. A metadata flag is a promise; a running binary is proof.**

## Invariants that keep trim/AOT safety from eroding
1. **The framework's own JSON stays source-generated** (`MetatronJsonContext`); no reflection-based serialization
   enters Metatron's own surface.
2. **The open payload seam stays explicitly annotated** (`[RequiresUnreferencedCode]`/`[RequiresDynamicCode]`) and
   is the consumer's responsibility - it is never quietly made reflective inside the core.
3. **The executed harness is the gate.** `verify-trim` + `verify-aot`, run on all three OSes, are the proof; if
   either ever fails (or emits an `IL2xxx`/`IL3xxx`), trim/AOT safety is revoked until fixed - not papered over.
4. **No consumer-side suppression is required for the real path.** A consumer trims/AOTs at default settings
   (`VerifyReferenceTrimCompatibility` off) and it works; only opting into that metadata flag re-introduces the
   vendor `IL2125`s, which is consumer policy, not a Metatron defect.

## Executable proof
`tests/Metatron.TrimConsumer/` (the harness) + `scripts/verify-trim.*` (trimmed single-file, publish-and-run) +
`scripts/verify-aot.*` (NativeAOT, publish-and-run) + `scripts/xplat-run.ps1 -Target trim|aot -On all` (ships the
committed branch to Linux-x64 and the Mac/arm64 and runs each there). **Captured this session, all green on all
three shipping OSes:** win-x64, linux-x64, and osx-arm64 (Mac) - **both** the trimmed single-file **and** the
NativeAOT binary run the full behavioral suite green, with zero IL2xxx/IL3xxx. Build-host prerequisites, per
platform: Windows VS C++ toolchain (`verify-aot.ps1` puts `vswhere` on PATH so ILCompiler's link step resolves);
Linux `clang` + `zlib1g-dev`; macOS Xcode Command Line Tools. **macOS NativeAOT additionally emits cosmetic clang
module-cache warnings** for Apple's SDK static libraries (built with `-gmodules`; the module cache is absent at
link time) - they degrade debug-info only, are NOT IL2xxx/IL3xxx, and the binary links and runs green. They are an
Apple-SDK/clang artifact, not a Metatron defect.

## Consequences
- (+) A consumer can ship Metatron in a **trimmed or NativeAOT single-file binary** - proven, not promised, on
  all three shipping OSes. This is the deployment shape cloud/CLI consumers ([internal project], [internal project]) want.
- (+) The proof is **behavioral**: it exercises the encrypted store, the chain, unknown kinds, and crypto-shred
  through the trimmed/AOT binary, so it catches the runtime-only failures that static analysis cannot.
- (−) `VerifyReferenceTrimCompatibility=true` is **not** clean while pinned to vendor packages that don't
  self-attest `IsTrimmable`; a consumer who insists on that flag must `NoWarn IL2125` on their side. This is a
  third-party metadata limitation, documented, and orthogonal to the (proven) real safety.
- (−) NativeAOT publishing requires a platform C/C++ toolchain (VS C++ on Windows; `clang`+`zlib` on Linux; Xcode
  CLT on macOS) - a build-host prerequisite for the *consumer*, not a Metatron runtime dependency.

**Versioning:** test-harness + scripts + documentation, plus making `Metatron.Sqlite`'s already-emitted
`IsTrimmable` metadata explicit (identical emitted metadata). **No behavioral change, no public API change → no
version bump from this ADR** (the 0.24.0 bump is carried by the additive 0B cloud-durability features).
