// Sample 10 — Upcasting (evolving an event shape without rewriting history).
//
// A published `kind` is a forever compatibility contract — you never rename it. When an event's shape needs
// to change, you mint a new suffixed kind for the new shape, keep the old kind readable, and register an
// upcaster that upgrades the old shape to the current one on read (ADR-0010). Stored payloads are never
// rewritten by this; the upgrade happens in memory after deserialization, so an old v1 payload arrives at
// the consumer already in the current v2 shape — replay (and the replay oracle) see one shape.
//
//   run:  dotnet run
using Metatron.Samples.Upcasting;
using Metatron.Serialization;
using Metatron.Testing;

#region upcast
// Wire the evolution into the registry:
//   - the current shape (v2) under its new kind,
//   - the historical revision (v1) under its retired kind (read-only: no reverse mapping, so you can't
//     accidentally append a retired shape),
//   - an upcaster v1 -> v2 that supplies the field v1 never had ("unknown" author).
const string v1Kind = "note.added.v1";
const string v2Kind = "note.added.v2";
#region scenario-register
var registry = new EventKindRegistry()
    .RegisterCurrent<NoteAddedV2>(v2Kind)
    .RegisterRevision<NoteAddedV1>(v1Kind)
    .RegisterUpcaster<NoteAddedV1, NoteAddedV2>(v1 => new NoteAddedV2(v1.Text, Author: "unknown"));
var serializer = new EventSerializer(registry);
#endregion

#region scenario-read-old
// An old payload exactly as it was stored long ago, under the v1 kind (no Author field at all).
const string v1Json = """{"Text":"ship it"}""";

// Deserialize it. Because a v1->v2 upcaster is registered, the serializer returns the current shape.
var upgraded = serializer.DeserializePayload(v1Kind, v1Json);
#endregion
Console.WriteLine($"Stored as {v1Kind} {v1Json}  ->  read back as {upgraded.GetType().Name}: {upgraded}");
#endregion

// Verify the same thing the way a consumer's test suite would: a committed corpus of old payloads run
// through the upcaster chain to their expected current shapes. UpcastingFixture.AssertAll throws an
// aggregated report on any mismatch, so this doubles as a regression net against future evolution.
#region scenario-corpus
var corpus = new[]
{
    new UpcastExpectation
    {
        Kind = v1Kind,
        PayloadJson = v1Json,
        Expected = new NoteAddedV2("ship it", "unknown"),
    },
    // A v2 payload reads back unchanged: the chain does nothing once a payload is already current.
    new UpcastExpectation
    {
        Kind = v2Kind,
        PayloadJson = """{"Text":"already current","Author":"ada"}""",
        Expected = new NoteAddedV2("already current", "ada"),
    },
};

var fixturePassed = true;
try
{
    UpcastingFixture.AssertAll(serializer, corpus);
    Console.WriteLine($"UpcastingFixture: all {corpus.Length} committed old-payload cases upcast to the current shape.");
}
catch (InvalidOperationException ex)
{
    fixturePassed = false;
    Console.Error.WriteLine($"UpcastingFixture reported mismatches:\n{ex.Message}");
}
#endregion

// Self-verify: the v1 payload became the current v2 shape with the upcaster-supplied default, AND the
// committed corpus passed end-to-end.
var ok = upgraded is NoteAddedV2 { Text: "ship it", Author: "unknown" } && fixturePassed;
if (!ok)
{
    Console.Error.WriteLine(
        $"SAMPLE 10 FAILED: expected the v1 payload to upcast to NoteAddedV2(\"ship it\", \"unknown\") and the " +
        $"fixture corpus to pass; got {upgraded} (type {upgraded.GetType().Name}), fixturePassed={fixturePassed}.");
    return 1;
}

Console.WriteLine("OK: the old v1 payload arrives as the current v2 shape; the upcast corpus is green.");
return 0;
