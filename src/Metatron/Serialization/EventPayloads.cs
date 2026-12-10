using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Metatron.Security;

namespace Metatron.Serialization;

/// <summary>
/// The kind ↔ payload logic both serializers share (ADR-0002, ADR-0010): <see cref="EventSerializer"/> over a live
/// <see cref="EventKindRegistry"/> and <see cref="FrozenEventSerializer"/> over a frozen copy of one. Written once
/// so the two cannot drift; each serializer supplies only its three lookups (kind → type, type → kind, and the
/// upcaster from a type), which is the only place their behaviour differs.
/// </summary>
internal static class EventPayloads
{
    // The stable kind of @event. A RawUnknownEvent read back for an unregistered kind carries its original kind,
    // which is returned so a read-modify-rewrite round-trips losslessly (ADR-0001/0002) instead of throwing on
    // the fallback type.
    public static string KindOf(IEvent @event, Func<Type, string?> kindOfType)
    {
        ArgumentNullException.ThrowIfNull(@event);
        if (@event is RawUnknownEvent raw)
            return raw.Kind;
        return kindOfType(@event.GetType())
            ?? throw new InvalidOperationException($"No kind is registered for event type {@event.GetType()}.");
    }

    // A RawUnknownEvent emits its original payload JSON verbatim, not a reflective {"Kind","RawJson"} wrapper, so an
    // unknown kind round-trips byte-identically (ADR-0001/0002); that path takes no reflection and is trim/AOT-safe.
    [RequiresUnreferencedCode(IEventSerializer.ReflectivePayloadJson)]
    [RequiresDynamicCode(IEventSerializer.ReflectivePayloadJson)]
    public static string SerializePayload(IEvent @event, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(@event);
        if (@event is RawUnknownEvent raw)
            return raw.RawJson;
        return JsonSerializer.Serialize(@event, @event.GetType(), options);
    }

    [RequiresUnreferencedCode(IEventSerializer.ReflectivePayloadJson)]
    [RequiresDynamicCode(IEventSerializer.ReflectivePayloadJson)]
    public static IEvent DeserializePayload(
        string kind,
        string payloadJson,
        JsonSerializerOptions options,
        Func<string, Type?> typeOfKind,
        Func<Type, Func<IEvent, IEvent?>?> upcasterFrom)
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);
        ArgumentNullException.ThrowIfNull(payloadJson);

        // A crypto-shredded event (ADR-0018) reads its payload back as the defined marker
        // {"metatron.shredded":true}, which carries none of the event's own fields. Deserializing that into the
        // registered type would either throw a JsonException (a type with a `required` member — turning "this
        // stream was forgotten" into a hard read crash) or silently materialize a zeroed event masquerading as
        // real data. Short-circuit before the typed deserialize and preserve the marker as a RawUnknownEvent,
        // exactly like an opaque/unknown payload — never throw, never fabricate fields. The forgetting stays
        // visible; ShreddedPayload.IsShredded(raw.RawJson) detects it downstream.
        if (ShreddedPayload.IsShredded(payloadJson))
            return new RawUnknownEvent(kind, payloadJson);

        // A payload that does not fit its registered type throws System.Text.Json's own JsonException, unwrapped, so
        // its Path, LineNumber and BytePositionInLine reach the caller.
        if (typeOfKind(kind) is { } type && JsonSerializer.Deserialize(payloadJson, type, options) is IEvent typed)
        {
            // Surface the current shape: chain registered upcasters (oldest → … → current) on read only
            // (ADR-0010). With none registered this returns the typed event unchanged — the zero-cost path.
            return ApplyUpcasters(typed, upcasterFrom);
        }

        // Fallthrough: either the kind is unregistered, or a registered kind whose payload is the JSON literal
        // `null` — System.Text.Json deserializes "null" to a null reference, which is not an IEvent, so the typed
        // branch above is skipped. Both cases preserve the raw JSON as a RawUnknownEvent: never throw, never
        // fabricate a zeroed typed event.
        return new RawUnknownEvent(kind, payloadJson);
    }

    // Applies the registered upcaster chain until the event reaches a type with no outgoing converter — the
    // current shape. With no upcasters registered this is a single failed lookup (the zero-cost path for
    // non-evolving consumers). A converter returning null is a loud error, never silent data loss.
    public static IEvent ApplyUpcasters(IEvent @event, Func<Type, Func<IEvent, IEvent?>?> upcasterFrom)
    {
        while (upcasterFrom(@event.GetType()) is { } convert)
        {
            @event = convert(@event)
                ?? throw new InvalidOperationException($"The upcaster from {@event.GetType()} returned null.");
        }

        return @event;
    }
}
