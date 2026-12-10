# ADR-0069 - Metatron: AAD scope-binding for wrapped per-stream keys

**Status:** Accepted
**Date:** 2026-06-18
**Builds on:** ADR-0018 (per-stream wrapped keys), ADR-0036 (payload AAD stream binding). Round 2 finding **M-62-adjacent** / **B3**.

## Context
Per-stream key wrap/unwrap uses empty AAD (`NoAssociatedData`, by an ADR-0036-era backward-compat decision), so a wrapped key is not cryptographically bound to its scope and could in principle be transplanted between scope rows. Transplant is already blocked at the *payload* layer (ADR-0036); the *key-wrap* layer is the remaining gap.

## Decision
Bind the **scope as AAD** when wrapping **new** per-stream keys, and **version the wrap format** (a format/codec marker, as elsewhere). Keep a **legacy unwrap fallback** for existing empty-AAD rows so current databases keep opening. This hardens the key layer to match the payload layer - closing a gap, not patching a live exploit.

## Consequences
- (+) Wrapped-key transplant is rejected on new rows; defense-in-depth matches the payload layer.
- (−) Format versioning + legacy fallback to maintain; covered by back-compat tests.
- (=) Existing DBs read unchanged via the fallback.

**Versioning:** additive (versioned format + fallback) → minor bump on landing.
