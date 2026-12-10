# Spec - Metatron upcasting (event revisions)

> How event shapes evolve in the kind registry. The *why* lives in
> [ADR-0010](../adr/0010-upcasting-event-revisions.md); this is the *what* and *how*. The serialization base (stable
> kinds, `RawUnknownEvent`) is ADR-0002's; the permanent rule for kinds is ADR-0001's.

## Model

Event shapes change; history does not. A published `kind` is never renamed, so a changed shape gets a **new kind with
a suffix** (`note.added.v1` becomes `note.added.v2`), and the old kind string stays forever. So revisions key on the
**kind**. A retired kind keeps a type to deserialize into (its historical CLR shape), and **upcasters** (pure
converters from one type to the next) carry old shapes forward to the current one, **on read only**. This mechanism
never rewrites a stored payload; rewrites stay behind the ADR-0007 maintenance door. Metatron owns the mechanism;
consumers own the payload shapes.

## Surface

| Member (package) | Contract |
| --- | --- |
| `EventKindRegistry.RegisterCurrent<TEvent>(string kind)` (`Metatron`) | The **current** type for a kind: written on append, and the final shape on read. It is the same as the original `Register`, which stays for compatibility; the explicit name pairs with the revision methods. |
| `EventKindRegistry.RegisterRevision<TEvent>(string kind)` (`Metatron`) | A **historical** type to deserialize a retired kind into. **Read-only**: it has no reverse mapping, so serializing or appending an instance of a revision type fails loudly. A retired kind cannot come back on the write path. |
| `EventKindRegistry.RegisterUpcaster<TFrom, TTo>(Func<TFrom, TTo> upcaster)` (`Metatron`) | A pure converter, applied on read. Converters chain automatically (oldest, …, current). Each source type has at most one outgoing converter; a converter to the same type, a second converter from one source, and a cycle are all rejected **at registration**. A converter that returns null throws a loud `InvalidOperationException`. It **must** be deterministic, because replay through upcasters is part of what the replay oracle checks. |
| `EventKindRegistry.Validate()` (`Metatron`) | A reachability check when the registry is wired: every registered type's converter chain must end at a **current** type (one that can be appended). When a link in the middle is missing, it throws an `InvalidOperationException` that names the dead-end type; otherwise that bug shows up later as reads that stop at the wrong shape. A registry with no revisions and no upcasters always passes. Call it once after wiring (for example, at startup), so a missing link fails then, not as bad reads later. |
| `EventKindRegistry.Freeze(JsonSerializerOptions?)` → `IEventSerializer` (`Metatron`) | The recommended build step for production ([ADR-0034](../adr/0034-frozen-event-serializer.md)). It runs `Validate()`, so the reachability check is **mandatory**, not optional, and returns an **immutable, thread-safe** serializer over a **frozen** copy of the registry. Later registrations on the source registry cannot change it, and concurrent reads need no lock (`FrozenDictionary`). It behaves exactly like `EventSerializer`; only the guarantees differ. Wire everything, then freeze once at startup. `Freeze(JsonSerializerContext)` is the trim-safe variant (see below). |
| `UpcastExpectation` and `UpcastingFixture.AssertAll(serializer, corpus)` (`Metatron.Testing`) | The regression net: a committed corpus of cases (a kind, the raw historical JSON, the expected current event). It checks every case and throws **one** report that lists every mismatch. It depends on no assertion library, and compares by value equality (records have it built in). |

`IEventSerializer` does not change: `DeserializePayload(kind, json)` now applies the converter chain after the typed
deserialize. Two rules hold. A kind with no registered revisions or upcasters behaves exactly as before: the chain
lookup is one failed dictionary lookup, so it costs nothing. And unknown kinds still fall back to `RawUnknownEvent`,
losing nothing.

## Semantics

- **Deserializing kind `k`:** resolve `k`'s registered type (current or revision), deserialize into it, then, while
  the result's type has an outgoing converter, apply it; return the result. A chained read ends at the current type,
  so serializing the result again (`KindOf`) gives the current kind.
- **Chains always end.** The registration rules make the converter graph a set of chains with no cycles, so a read
  always terminates. Ending is not the same as being correct: a chain can end at an older, non-current type when a
  link is missing. `Validate()` closes that gap: it follows every registered type to the end of its chain and refuses
  any that does not end at a current type.
- **Dispatch uses the kind and the CLR type only.** The envelope's `SchemaVersion` stays consumer-owned metadata and
  is **not** used to choose a revision. A shape change under the same kind and the same version has no supported
  path; the supported path is a new kind with a suffix.

## Trim and AOT consumers

`DeserializePayload` uses reflection-based `System.Text.Json` (marked `RequiresUnreferencedCode` and
`RequiresDynamicCode`). So a trimmed or ahead-of-time compiled consumer (NativeAOT, IL2CPP) supplies a
source-generated `JsonSerializerContext` that includes **every** type the registry can deserialize into: each current
type **and every registered revision type**. If the trimmer removed a retired revision's type, that historical `kind`
would fail to deserialize at runtime, even with its converter chain registered.

The **supported path** ([ADR-0055](../adr/0055-source-generated-serialization.md)) is
`EventSerializer.SourceGenerated(registry, MyJsonContext.Default)`, or `registry.Freeze(MyJsonContext.Default)`. It
uses the source-generated context to resolve payload types and **checks at construction** that the context covers
every registered kind, current and revision. A gap throws an actionable error that names the missing kind and type,
instead of a retired kind breaking on read in the trimmed or AOT build. The context must use default options: no
naming policy, key policy, number handling, reference handling, converters, string enums or other setting that reaches
the bytes. A type the context generates in Metadata mode takes the context's own options, so such a setting could
change the bytes written or the values read back. After the coverage check, `Freeze` refuses with an
`ArgumentException` that names the setting and the fix: a context that sets `UseStringEnumConverter` to true in
`[JsonSourceGenerationOptions]`; a context whose `Options` differ from the default options in any setting that reaches
the bytes, whether `[JsonSourceGenerationOptions]` set it or the options the context was built with; and a context with
a `[JsonSerializable]` type in serialization-only mode (`JsonSourceGenerationMode.Serialization`). It reads the
generation attributes on the context's type and on each of its base types. `Freeze(JsonSerializerOptions)` and the
`EventSerializer` constructor refuse options with a serialization-only context among their resolvers, a combined
resolver's included, and keep a copy of the options, so a later change to the caller's instance does not reach the
serializer. The reflection-based `EventSerializer`
constructor remains the fallback when trimming and AOT do not matter. Unknown or unregistered kinds still fall back to
`RawUnknownEvent` with no reflection, so the forward-compatible path stays safe under trimming and AOT.
`tests/Metatron.TrimConsumer` runs the `SourceGenerated` path in a trimmed publish and a NativeAOT publish.

## Design decisions (within ADR-0010)

- **Revisions key on the kind, not on `SchemaVersion`.** That follows the permanent rule (a changed shape gets a new
  kind with a suffix), keeps `IEventSerializer` unchanged, and matches the suffixed-kind pattern consumers already
  use. The names `RegisterCurrent`, `RegisterRevision` and `RegisterUpcaster` map directly onto the registration calls
  consumers already make.
- **Where the chain is applied.** It is applied in one internal helper (`EventPayloads.ApplyUpcasters`), which the two
  serializers share: `EventSerializer` and the frozen serializer that `Freeze()` returns (`FrozenEventSerializer`,
  internal). The public surface grows by the three registration methods, `Validate()` and `Freeze()`, and the pair of
  testing helpers.
- **`UpcastingFixture.AssertAll` collects every failure into one exception**, because a regression net should report
  all the damage, not only the first hit.
