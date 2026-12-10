# Event kinds are forever

A kind is the name of what happened, such as `ledger.deposited.v1`. The store writes it into every event, and
events are never edited in everyday use, so a kind you have written once stays in your data for good. Choose kinds with care, never rename
one, and give a changed payload shape a new kind.

## What a kind is

An event has a kind and a payload. The payload is your data as JSON text. Metatron stores it and never reads it.
Your code reads the kind to decide what the payload means: a projection switches on it, and a serializer uses it to
pick the .NET type to read the payload into.

## Naming a kind

Metatron requires only that a kind is not empty and not all white space. An empty kind throws
`ArgumentException` when you append. The samples follow a convention that works well:

- lower case, with dots: the area, then what happened, in the past tense;
- a version suffix, `.v1`, so that a new shape can be `.v2`.

Write each kind once, as a constant, and use the constant everywhere:

[!code-csharp[](../../../../samples/00-getting-started/LedgerKinds.cs#kinds)]

## Never rename a kind, never reuse one

The events already in your log keep the old kind string. If you rename a kind in your code, your code no longer
recognizes those events. If you reuse a kind for a different shape, your code reads old payloads into the wrong
shape. Either error can be silent: often no exception tells you.

So a published kind is a contract with your own past data, and with every program that reads it. When the meaning
or the shape must change, add a new kind.

## The registry: kinds to .NET types

If you prefer typed events to raw JSON, map each kind to a record type with an
<xref:Metatron.Serialization.EventKindRegistry>, and read and write payloads with a serializer. Your event types
implement the marker interface <xref:Metatron.Serialization.IEvent>:

[!code-csharp[](../../../../samples/09-unknown-kind/Program.cs#registry)]

The registry refuses a kind or a type that is already mapped to something else. For production, get the
serializer from `registry.Freeze()`. It checks the registry once and returns a serializer that cannot change and is
safe to share across threads. A trimmed or native AOT (ahead-of-time compiled) app passes its source-generated JSON
context to `Freeze`; the [README](https://github.com/Architekt909/Metatron#known-issues-and-limitations) explains
the rules for that context.

## An unknown kind is kept, not lost

A reader can meet a kind it does not know: a newer version of your app wrote it, or another program did. The
serializer does not throw. It returns a <xref:Metatron.Serialization.RawUnknownEvent>, which keeps the kind and the
exact JSON:

[!code-csharp[](../../../../samples/09-unknown-kind/Program.cs#unknown-kind)]

Write your projections the same way: a kind they do not know changes nothing. The projection in Getting started
does this with its `_ => 0m` arm. Then an old reader keeps working when a new kind appears.

## Changing a payload's shape: a new kind and an upcaster

Suppose a note gains an author. Keep the old kind readable and add a new one:

1. Register the new shape as the current one, under a new kind (`note.added.v2`). New events use it.
2. Register the old shape as a revision, under the old kind (`note.added.v1`). The serializer then reads old
   events but refuses to serialize a new event of the old shape.
3. Register an upcaster: a function that converts the old shape to the new one as it is read.

[!code-csharp[](../../../../samples/10-upcasting/Program.cs#upcast)]

The stored payloads never change. The conversion happens in memory every time an old event is read, so code that
reads through the serializer sees only the current shape. Upcasters chain: a `.v1` event passes through the
`.v1` to `.v2` upcaster and then the `.v2` to `.v3` one. An upcaster must be deterministic, because replay runs it
every time.

Two cautions:

- Upcasters run inside the serializer's `DeserializePayload`. A projection that parses the envelope's JSON itself
  sees the kind and the payload exactly as they were stored, and must handle every kind it meets.
- A missing link in a chain is caught by `Freeze()` (or `Validate()`), not at the first read. Call one of them at
  startup.

To check that old payloads keep reading as your types change, commit a set of old payloads and their expected
current shape, and run them through `UpcastingFixture.AssertAll` from the `Metatron.Testing` package in a test.
[Sample 10](https://github.com/Architekt909/Metatron/blob/main/samples/10-upcasting/Program.cs) does this.

The deeper reasons are in
[ADR-0002](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0002-flight-recorder.md) (kinds and unknown
events) and [ADR-0010](https://github.com/Architekt909/Metatron/blob/main/docs/adr/0010-upcasting-event-revisions.md)
(upcasting).
