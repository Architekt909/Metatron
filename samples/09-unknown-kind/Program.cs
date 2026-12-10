// Sample 09 — Unknown kind (forward compatibility).
//
// Metatron stores events as an opaque `kind` string + JSON payload, and (de)serializes them by looking the
// kind up in an EventKindRegistry — NOT by compile-time polymorphism. The payoff (ADR-0002): a payload whose
// kind is NOT registered does not throw and is not lost. It deserializes to RawUnknownEvent, which preserves
// the original JSON verbatim. So an old reader can carry a brand-new event kind through unharmed — replay
// stays total, and adding an event kind needs zero Metatron change.
//
//   run:  dotnet run
using Metatron.Samples.UnknownKind;
using Metatron.Serialization;

#region registry
// A registry that knows exactly ONE kind. Everything else is, by construction, "unknown" to this reader,
// which is precisely the forward-compatibility case we want to exercise.
var registry = new EventKindRegistry()
    .Register<GreetingAdded>("greeting.added.v1");
var serializer = new EventSerializer(registry);

// --- A known kind round-trips to its CLR type. ---
var original = new GreetingAdded("hello", Volume: 11);
var kind = serializer.KindOf(original);                 // "greeting.added.v1"
var json = serializer.SerializePayload(original);       // {"Text":"hello","Volume":11}
var knownBack = serializer.DeserializePayload(kind, json);
Console.WriteLine($"Known kind '{kind}' -> {knownBack.GetType().Name}: {knownBack}");
#endregion

#region unknown-kind
// --- An unknown kind does not throw: it becomes RawUnknownEvent, preserving the JSON byte-for-byte. ---
// Imagine a newer producer emitted this; our older reader has never heard of "telemetry.recorded.v7".
const string unknownKind = "telemetry.recorded.v7";
const string unknownJson = """{"cpu":0.87,"host":"edge-3","tags":["hot","west"]}""";
var unknownBack = serializer.DeserializePayload(unknownKind, unknownJson);
Console.WriteLine($"Unknown kind '{unknownKind}' -> {unknownBack.GetType().Name} (JSON preserved, nothing thrown)");
#endregion

// Self-verify both halves:
//   1. the known kind round-tripped to the right type with equal content;
//   2. the unknown kind became a RawUnknownEvent that preserved the kind AND the exact JSON (lossless).
var knownOk = knownBack is GreetingAdded g && g == original;
var unknownOk = unknownBack is RawUnknownEvent raw
    && raw.Kind == unknownKind
    && string.Equals(raw.RawJson, unknownJson, StringComparison.Ordinal);

if (!knownOk || !unknownOk)
{
    Console.Error.WriteLine(
        $"SAMPLE 09 FAILED: knownRoundTrip={knownOk}; unknownLossless={unknownOk} " +
        $"(got type {unknownBack.GetType().Name}, json '{(unknownBack as RawUnknownEvent)?.RawJson}').");
    return 1;
}

Console.WriteLine("OK: the registered kind round-tripped to its type; the unknown kind round-tripped losslessly via RawUnknownEvent.");
return 0;
