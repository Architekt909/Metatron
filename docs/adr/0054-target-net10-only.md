# ADR-0054 - Metatron: target net10.0 only (no net8 multitarget)

**Status:** Accepted
**Date:** 2026-06-18
**Builds on:** ADR-0021 (rename / 0.x line), ADR-0003 (packaging). Round 2 cross-model pre-launch audit finding **M-28 / M-59** (the TFM half - the serializer half is ADR-0055).

## Context
The audit folded three claims into one recommendation ("net10.0-only excludes Unity/Godot + LTS"); two of the three are wrong, verified against current vendor docs:
- **Unity does not consume `net8.0` or `net10.0` libraries.** Unity (Mono) consumes `.NET Standard 2.1` / `.NET Framework`; a net8 target buys zero Unity reach. When Unity's CoreCLR migration ships (Unity 6.8, not production-ready in 2026 by Unity's own statements), it targets **.NET 10** - so the existing net10 target becomes Unity-consumable then, with no change here.
- **net10 IS the current LTS** (supported through Nov 2028). net8 is the *previous* LTS (support ends Nov 10 2026). "net8 for LTS adopters" is inverted.
- **Godot** (current) defaults C# projects to net8.0, but a project can target net10 with a one-line csproj change; the maintainers are moving their own default toward net10.

## Decision
Metatron 0.x packages target **`net10.0` only**. No `net8.0` multitarget.
- Adding a TFM later is non-breaking; removing one is breaking. So net8 is reopened only on a real Godot user hitting friction - consistent with the "reopen on a real user, not a hunch" rule.
- A one-line note tells Godot users to set `<TargetFramework>net10.0</TargetFramework>`.

## Not in scope / by design
- **Unity support is absent, by design, for two independent reasons:** (1) reach - Unity needs a `netstandard2.1` surface we do not ship in 0.x; (2) AOT - Unity's IL2CPP backend cannot run reflection-based serialization (addressed independently by ADR-0055). Expected auto-resolution: Unity's CoreCLR migration lands on .NET 10, at which point the existing target suffices, provided ADR-0055's source-gen path is in place.

## Consequences
- (+) Smallest build/test matrix; no conditional compilation; no carrying a runtime whose support ends Nov 2026.
- (+) "Works in a Godot project" is true with a one-line TFM bump; reopenable to a net8 multitarget on real demand.
- (−) Default-config Godot 4.4-era projects (net8.0) need that one-line bump to consume Metatron until Godot's own default moves to net10.
- (=) No public copy may claim Unity support (untrue today; gated on the netstandard + source-gen workstream, not shipped).

**Versioning:** no code change; project/packaging stance recorded so the audit stops re-flagging it.
