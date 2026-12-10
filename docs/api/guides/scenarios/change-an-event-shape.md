# Change an event's shape later

Your game adds an author to every note, or your app splits a name into first and last name. The log already holds
thousands of events in the old shape, and you must never rewrite them. Upcasting solves this: you keep the old shape
readable, and a small converter turns it into the new shape each time an old event is read.

The code comes from [sample 10](https://github.com/Architekt909/Metatron/tree/main/samples/10-upcasting).

## The rule behind it

A kind, such as `note.added.v1`, is a promise. Once an event with that kind is in a log, the kind keeps its meaning
forever. So you never rename a kind and never change its shape. A new shape gets a new kind with a new suffix:
`note.added.v2`.

## Steps

### 1. Keep both shapes as types

The old type stays in your code. It is now read-only history:

[!code-csharp[](../../../../samples/10-upcasting/Events.cs#scenario-shapes)]

### 2. Register the current kind, the old kind and a converter

[!code-csharp[](../../../../samples/10-upcasting/Program.cs#scenario-register)]

- `RegisterCurrent` names the shape you append from now on.
- `RegisterRevision` names an old shape you can still read. It is read-only: serializing an instance of it fails,
  so a retired shape cannot come back into the log.
- `RegisterUpcaster` adds a converter from one shape to the next. Converters chain: v1 to v2 to v3 runs both. The
  registry rejects a cycle, or a second converter from the same type, when you register it.

### 3. Read old events as the current shape

`DeserializePayload` reads the stored JSON into its registered type, then runs the converters:

[!code-csharp[](../../../../samples/10-upcasting/Program.cs#scenario-read-old)]

The result is a `NoteAddedV2` with the author `unknown`. The stored bytes do not change. Your fold and your replay
tests see one shape only.

### 4. Pin the old payloads with a test

Commit real old payloads, with the shape each must become, and check them all with
<xref:Metatron.Testing.UpcastingFixture> from `Metatron.Testing`. It throws one report that lists every case that
failed:

[!code-csharp[](../../../../samples/10-upcasting/Program.cs#scenario-corpus)]

Add a case every time you add a shape. Then a later change cannot quietly break old saves or old logs.

## Pitfalls

- **A missing link in the chain.** If v1 converts to v2 but v2 has no converter to v3, a v1 event stops at v2. Call
  `Validate()` on the registry once after you register everything; it names the type whose chain does not end at a
  current shape. In production, `registry.Freeze()` runs the same check and gives you an immutable, thread-safe
  serializer.
- **A converter that is not deterministic.** Replay must give the same state every time, so a converter must not
  read the clock, random numbers or the network. Fill a missing field with a fixed default, as the sample does with
  `unknown`.
- **Using `SchemaVersion` to pick the shape.** Metatron does not use it to choose a converter. The kind does that.
  `SchemaVersion` is your own metadata.
- **A kind your reader does not know.** That is not an error. It reads as a `RawUnknownEvent` that keeps the JSON
  intact, so an old build can read a log written by a newer one. See
  [sample 09](https://github.com/Architekt909/Metatron/tree/main/samples/09-unknown-kind).
- **Trimmed or native AOT apps** need a source-generated JSON context that covers every current kind and every
  revision type. The README's known issues explain how.

## Read next

- [Save a game](save-a-game.md): why old saves must keep loading.
- [Test code that uses Metatron](test-your-code.md): the replay oracle checks replay through your converters too.
- The design: [ADR-0010](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0010-upcasting-event-revisions.md).
