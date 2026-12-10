# ADR-0055 - Metatron: AOT/trim-safe source-generated serialization

**Status:** Accepted · **Refined by [ADR-0124](0124-a-frozen-context-uses-default-options.md)** (a frozen source-generated context uses default options)
**Date:** 2026-06-18
**Builds on:** ADR-0001 (the event log / `EventSerializer`), ADR-0010 (upcasting / event revisions). Round 2 finding **M-28 / M-59** (the serializer half - the TFM half is ADR-0054).

## Context
The typed serialize/upcast path is reflective: it carries `RequiresUnreferencedCode` / `RequiresDynamicCode`, so it breaks trimming and NativeAOT and is unusable under IL2CPP (Unity) and other AOT/IL2CPP targets. This is a **code-shape** problem, independent of the target framework - switching TFMs does not touch it.

## Decision
Provide a **first-class source-generated `System.Text.Json` path** (`JsonSerializerContext`) so serialization code is emitted at build time instead of reflected at runtime.
- The reflective path may remain as a non-AOT fallback, clearly annotated; the source-gen path is the trim/AOT-safe default for AOT-targeting consumers.
- Elevate AOT/trim support to the README only after it is runtime-verified (claims-audit gate - a CC check on the live repo).

## Consequences
- (+) NativeAOT and trimming become usable; IL2CPP-friendliness becomes possible (the remaining Unity gap is then `netstandard2.1`, per ADR-0054).
- (+) Matches the anti-chimera rigor: the engine stops depending on runtime reflection for a core path.
- (−) Consumers with open/polymorphic payload types must register them with the context; documented.
- (=) On-disk bytes and the tamper-evident chain are unaffected (serialization shape is unchanged; only the codegen mechanism changes).

**Versioning:** additive (new context + opt-in path) → minor bump on landing.
