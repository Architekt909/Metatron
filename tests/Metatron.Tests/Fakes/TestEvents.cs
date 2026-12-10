using Metatron.Serialization;

namespace Metatron.Tests.Fakes;

/// <summary>A simple consumer event used to exercise registry-based serialization.</summary>
internal sealed record SampleEvent(int Value, string Note) : IEvent;

/// <summary>A second consumer event, to verify multiple registrations coexist.</summary>
internal sealed record OtherEvent(string Name, bool Flag) : IEvent;

/// <summary>
/// A consumer event with a <c>required</c> member — the shape that makes <c>System.Text.Json</c> THROW a
/// <see cref="System.Text.Json.JsonException"/> when the JSON omits it (e.g. the crypto-shredded marker
/// <c>{"metatron.shredded":true}</c>, which carries none of the event's own fields). Used to pin the contract that
/// reading a shredded payload back through the typed serializer must yield the defined shredded result, not
/// crash on the missing required property.
/// </summary>
internal sealed record RequiredFieldEvent : IEvent
{
    public required string AccountId { get; init; }
    public required decimal Amount { get; init; }
}
