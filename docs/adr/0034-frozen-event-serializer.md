# ADR-0034 - Metatron: a Freeze() build step for an immutable, validated, thread-safe serializer

**Status:** Accepted
**Date:** 2026-06-16
**Builds on:** ADR-0002 (the stable-kind registry / `EventSerializer`), ADR-0010 (upcasting / event
revisions - introduced the registry's chain logic and the opt-in `Validate()` reachability check).
**Amends nothing** - this is purely additive: `EventSerializer` and every registration method stand
unchanged.

## Context
ADR-0010 added upcaster chains and a `Validate()` method that catches the "missing middle" - a registry
where, say, `V1→V2` is wired and `V3` is the current type but `V2→V3` was forgotten, so a read of a `V1`
payload silently stops at a `V2`-shaped event with no error. `Validate()` walks every registered type's
chain and throws a clear error naming the dead-end edge.

Two gaps remained (cross-model finding M-27):

1. **`Validate()` is opt-in.** Nothing forces a consumer to call it. A registry can be wired with a missing
   middle, handed to `new EventSerializer(registry)`, and ship - the half-upgrade surfaces only as subtly
   wrong reads in production, exactly the failure `Validate()` exists to prevent. A *validating build step*
   that yields the serializer is the way to make the check unskippable.
2. **`EventSerializer` reads a mutable registry live and is not thread-safe.** It holds a reference to the
   `EventKindRegistry` and looks up its `Dictionary` maps on every read. `Dictionary` reads are safe only
   when no thread is writing; if a consumer mutates the registry (registers a late kind) while another
   thread deserializes, the lookup can tear or throw. There was no serializer that was immutable and safe by
   construction.

Both are kernel-quality concerns: the serializer sits on the read path of a system of record, and "did you
remember to validate?" plus "is it safe to share across threads?" should be answered by the type system, not
by consumer discipline.

## Decision
**Add `EventKindRegistry.Freeze(JsonSerializerOptions? options = null) → IEventSerializer`: a build step that
validates, then returns an immutable, thread-safe serializer over a frozen snapshot of the registry.**

- **Validation is mandatory.** `Freeze()` calls `Validate()` first, so a missing-middle (or any chain that
  dead-ends at a non-current type) throws the same clear, edge-naming `InvalidOperationException` - but now
  it is impossible to obtain the serializer without passing the check. Wire the registry fully, freeze once at
  startup, fail loud *then* rather than as corrupt reads later.
- **The result is an immutable snapshot.** `Freeze()` constructs a `FrozenEventSerializer` (internal sealed)
  holding `FrozenDictionary` copies of the kind→type, type→kind, and upcaster maps taken at freeze time. It
  shares no mutable state with the source registry, so **later registration on that registry cannot change how
  the frozen serializer reads.** This is the difference from `new EventSerializer(registry)`, which keeps
  reading the live (mutable) registry.
- **It is thread-safe by construction.** `FrozenDictionary` lookups need no lock and nothing in the frozen
  serializer mutates after construction, so any number of threads can deserialize concurrently with no torn
  reads - without the consumer wrapping access in a lock or freezing their own registration discipline.
- **Behaviour is otherwise identical** to `EventSerializer` over the same registry: same kind dispatch, same
  upcaster chaining, same `RawUnknownEvent` fallback for unknown kinds, same shredded-marker short-circuit
  (ADR-0018 / M-29). Only the *guarantees* differ.
- **`EventSerializer` stays.** The live-registry serializer remains for the simple/test cases and for
  consumers who deliberately want a serializer that tracks an evolving registry. `Freeze()` is the recommended
  production path; it is not mandatory.

### Why a frozen snapshot, not "lock the registry in place"
The considered alternative was a mutable flag (`registry.Seal()` that flips it read-only and makes
`EventSerializer` lock-free against it). Rejected: a snapshot is simpler and stronger - it cannot be unsealed,
it isolates the serializer from *any* later change to the source object, and `FrozenDictionary` is the in-box,
read-optimized structure for exactly this "build once, read forever, concurrently" shape. A seal flag would
still leave one mutable object shared across threads and one more state (`sealed`/`unsealed`) to reason about.

## Consequences
- (+) **The missing-middle can't ship.** Validation is now a precondition of getting a production serializer,
  so a forgotten upcaster link fails loudly at startup. Proven by a regression: `Freeze()` on a registry with
  `V1→V2` wired but `V2→V3` missing throws, naming `V2` as the dead-end.
- (+) **Safe to share across threads with no consumer ceremony.** A frozen serializer reads correctly under
  heavy concurrent access (proven by a 16-thread × 500-read test) and is provably isolated from later source
  registration (proven by a snapshot test).
- (=) **Additive, no behavioral change to existing code.** `EventSerializer`, every registration method, the
  upcasting semantics, `RawUnknownEvent` fallback, the goldens, the trace, and the replay oracle are all
  unchanged. The only public-surface change is the new `Freeze` method (public-API golden re-baselined for the
  single added line).
- (−) **Two serializers now exist** (`EventSerializer` live + the frozen one behind `Freeze()`). Documented:
  use `Freeze()` for production, `new EventSerializer(...)` for the simple/test path or a deliberately-live
  registry.

**Versioning:** additive API → minor bump on landing (0.x). The frozen serializer type is internal; the only
new public member is `EventKindRegistry.Freeze`.
