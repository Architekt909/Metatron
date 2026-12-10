# ADR-0124: a frozen source-generated context uses default options

**Status:** Accepted
**Date:** 2026-12-09
**Refines:** [ADR-0055](0055-source-generated-serialization.md), whose line 19 says on-disk bytes are unaffected by the
source-generated road. This ADR states the condition under which that holds, and makes `Freeze` refuse every context
that breaks it. The rest of ADR-0055 stands.

## Context

`EventKindRegistry.Freeze(JsonSerializerContext context)` promised the bytes of `Freeze()`. Up to 0.57.0 it said a
context's own options were not carried, its naming policy included, and it refused only `UseStringEnumConverter`,
converters and serialization-only types.

That promise held only for the root type. A source-generated context builds metadata for every type it reaches with
its own options. A nested type generated in metadata mode therefore took the context's naming policy, key policy,
number handling or reference handling, whatever `Freeze` did with the root. Measured on 0.57.0: a context built with
Web defaults wrote a nested member as `"innerValue"` where `Freeze()` wrote `"InnerValue"`, and on replay that member read
back as its default value with no error. A camelCase key policy changed dictionary keys the same way, and
`NumberHandling.WriteAsString` wrote numbers that `Freeze()`'s reader refuses.

A rule that depends on which generation mode each nested type got cannot be checked or kept.

## Decision

1. **A frozen context uses default options.** `Freeze(context)` compares every byte-relevant property of
   `context.Options` with the options `Freeze()` builds, and throws `ArgumentException` (`ParamName` `context`) at the
   first difference, naming the property and the context. One table holds the compared properties
   (`SourceGenContextCheck.ComparedOptions`). Only `TypeInfoResolver`, `TypeInfoResolverChain`, `IsReadOnly` and
   `DefaultBufferSize` are exempt (`ExemptOptions`): they do not change the bytes.
2. **A new framework property cannot slip past.** A test reflects over the public instance properties of
   `JsonSerializerOptions` and fails when one is in neither list. A .NET upgrade that adds a setting therefore stops
   the build until someone decides whether it changes the bytes.
3. **The obsolete `IgnoreNullValues` is compared.** It still leaves nulls out of the bytes. Its getter is read under
   one scoped `SYSLIB0020` suppression that carries that reason.
4. **The options road keeps what it checked.** `Freeze(JsonSerializerOptions)` and `new EventSerializer(registry,
   options)` keep a copy of the options they checked, so a later change to the caller's object cannot reach the
   serializer. A copy, not `MakeReadOnly`: `MakeReadOnly()` throws when the options have no resolver, and
   `MakeReadOnly(true)` is not safe under trimming or NativeAOT.
5. **A serialization-only context is found at any depth** of the resolver chain, including inside a resolver that
   `JsonTypeInfoResolver.Combine` built.
6. **The way to keep camelCase bytes** is to name each property with `[JsonPropertyName]` and drop the policy. Both
   samples now do this, and their golden traces and old saves read back byte for byte.

## Consequences

- A consumer whose context sets a naming policy, key policy, number handling, reference handling, string enums,
  converters or another byte-relevant setting now fails at `Freeze`, with the property in the message. This is a
  breaking change, shipped as a minor release on `0.x`.
- Events appended before `Freeze` is called, for example raw `EventData`, stay written. Stored bytes never change.
- Rejected: accepting a naming policy and ignoring it, as before. It is true for the root type only, and a nested
  type would read back wrong with no error.
- Rejected: checking only the settings each generation mode applies. That rule depends on generator internals the
  consumer cannot see, and it would silently drift with the next .NET release.
- Open: a context wrapped with `WithAddedModifier` is still not seen on the options road.
