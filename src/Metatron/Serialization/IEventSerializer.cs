using System.Diagnostics.CodeAnalysis;

namespace Metatron.Serialization;

/// <summary>
/// Maps consumer event objects to and from the opaque <c>kind</c> / <c>payload</c> pair stored in an
/// <see cref="EventEnvelope"/>. An unknown kind deserializes to <see cref="RawUnknownEvent"/> (ADR-0002).
/// </summary>
public interface IEventSerializer
{
    /// <summary>
    /// Trim/AOT warning text for the payload (de)serialization members. Consumer event types are resolved at
    /// runtime from the open <see cref="EventKindRegistry"/> (ADR-0001 opacity), so payload JSON is inherently
    /// reflection-based and Metatron cannot source-generate it for the consumer. A trimmed or AOT consumer makes
    /// its payload path safe with the first-class source-gen path (ADR-0055):
    /// <see cref="EventSerializer.SourceGenerated(EventKindRegistry, System.Text.Json.Serialization.JsonSerializerContext)"/>
    /// (or <see cref="EventKindRegistry.Freeze(System.Text.Json.Serialization.JsonSerializerContext)"/>), passing a
    /// source-generated <c>JsonSerializerContext</c> covering every kind it registers — validated up front.
    /// </summary>
    const string ReflectivePayloadJson =
        "Event payload (de)serialization reflects over consumer event types registered at runtime in " +
        "EventKindRegistry. For trimmed or AOT consumers, build the serializer with " +
        "EventSerializer.SourceGenerated(registry, MyJsonContext.Default) (or registry.Freeze(MyJsonContext.Default)): " +
        "a source-generated JsonSerializerContext covering every registered event type, validated at construction.";

    /// <summary>
    /// The stable kind registered for the runtime type of <paramref name="event"/>. A
    /// <see cref="RawUnknownEvent"/> returns its own <see cref="RawUnknownEvent.Kind"/>, so an event read back
    /// under an unregistered kind is written back under that same kind.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="event"/> is null.</exception>
    /// <exception cref="InvalidOperationException">No kind is registered for the event's runtime type.</exception>
    string KindOf(IEvent @event);

    /// <summary>Serializes <paramref name="event"/> to its JSON payload (no kind wrapper).</summary>
    [RequiresUnreferencedCode(ReflectivePayloadJson)]
    [RequiresDynamicCode(ReflectivePayloadJson)]
    string SerializePayload(IEvent @event);

    /// <summary>
    /// Deserializes <paramref name="payloadJson"/> for <paramref name="kind"/>; an unregistered kind yields
    /// a <see cref="RawUnknownEvent"/> preserving the original JSON.
    /// </summary>
    [RequiresUnreferencedCode(ReflectivePayloadJson)]
    [RequiresDynamicCode(ReflectivePayloadJson)]
    IEvent DeserializePayload(string kind, string payloadJson);
}
