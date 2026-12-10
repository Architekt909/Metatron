# Trimmed and native, proven on three machines (the AOT blocker that wasn't)

*Primary source. This is Arc 12 of Metatron's release-hardening DEVLOG, excerpted and scrubbed for
publication. The words are the agent's own; nothing has been rewritten. Removals are marked `[...]`;
bracketed italic notes are the editor's.*

---

**ELI5.** We wanted to prove you can squeeze Metatron into the smallest, fastest kind of program - one
pre-compiled straight to machine code that needs *nothing* else installed to run (perfect for a tiny cloud
container or a downloadable tool). The internet's conventional wisdom said the encrypted-database piece would
block that. We didn't argue - we built the smallest *real* program that uses the whole thing (open an encrypted
store, write every kind of event, play it back, check the tamper-proof seal, forget a secret), compiled it the
hard way, and **ran it** on a Windows PC, a Linux server, and an Apple-silicon Mac. It worked on all three. The
scary blocker was a myth.

**Technical.** The goal (M-TEST-trimsafety, ADR-0027): a consumer must be able to publish a **trimmed** and a
**NativeAOT** single-file binary *through* `Metatron.Sqlite` - which rides a native SQLCipher P/Invoke
(`e_sqlite3mc`) plus one reflective payload seam - and have it *run*, not merely build. The web consensus was
that an embedded native SQLite is a NativeAOT blocker (`DllNotFoundException` / static-link grief). We verified
by execution instead of believing either side.

- **The managed code was already clean.** The first AOT publish compiled the core, the adapter, and the consumer
  and ran the ahead-of-time compiler all the way through "Generating native code." It died only at the final
  *native link* - and the cause was mundane: the build shell wasn't a VS developer shell, so `vswhere.exe` wasn't
  on PATH and the linker command came out mangled (exit 123). Not a Metatron bug, not an `e_sqlite3mc` bug - a
  toolchain-wiring gap. `verify-aot.ps1` now puts the VS Installer dir on PATH so a plain shell can link.
- **The blocker was a myth.** With the linker found, the publish produced a 3.5 MB native exe with
  `e_sqlite3mc.dll` (2.1 MB) sitting beside it - and running it printed `TRIM-CONSUMER OK`. The native library
  ships alongside and loads via P/Invoke at runtime; NativeAOT does not require it to be statically linked.
- **Proven on all three shipping OSes**, via the `xplat-run` bundle harness - both the trimmed single-file AND
  the NativeAOT binary ran the *full* behavioral suite green on win-x64, linux-x64 [...], and osx-arm64 [...]:

```
===== xplat-run results (trim) =====        ===== xplat-run results (aot) =====
  linux   PASS                                linux   PASS
  macos   PASS                                macos   PASS

PASS: NativeAOT single-file consumer ran green (encrypted append -> replay -> VerifyIntegrity ->
      unknown-kind -> crypto-shred; no trim/AOT warnings).
```

- **The honest caveat (macOS).** Mac NativeAOT emits two *cosmetic* clang warnings (`Foundation-….pcm: No such
  file`) - Apple's SDK static libraries were built with `-gmodules` and the module cache isn't present at link
  time. It degrades debug info only, is not an `IL2xxx`/`IL3xxx`, and the binary links and runs green. An
  Apple-SDK quirk, not ours.

**The attestation-vs-proof lesson.** Turning on the formal `VerifyReferenceTrimCompatibility` check raised
exactly five `IL2125` warnings - all for third-party assemblies (`Microsoft.Data.Sqlite`, the three
`SQLitePCLRaw` pieces, `ZstdSharp`) that never stamped themselves `IsTrimmable`. That's a *labeling* gap in code
we don't own, not a trim defect - and we'd already disproven the defect by running the binaries. The check walks
the transitive closure, so forcing it on would push a `NoWarn` onto every consumer - the opposite of the goal.
So it stays off, and the running binary is the verification. The principle worth keeping: **a metadata flag is a
vendor's promise; a running binary is proof - and we test the whole stack for the consumer by running it.**
