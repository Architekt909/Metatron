using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Metatron.Serialization;

/// <summary>
/// The immutable, thread-safe <see cref="IEventSerializer"/> produced by
/// <see cref="EventKindRegistry.Freeze(JsonSerializerOptions?)"/> (Metatron ADR-0034). It holds frozen snapshots
/// of the kind↔type maps and the upcaster chain taken at freeze time, so (a) later mutation of the source
/// registry can never change how it reads — the wiring is sealed once — and (b) concurrent reads are safe by
/// construction: <see cref="FrozenDictionary{TKey,TValue}"/> lookups need no lock, and nothing here mutates after
/// construction. Behaviour is identical to <see cref="EventSerializer"/> over the same registry — both run the
/// shared <see cref="EventPayloads"/> logic; only the safety guarantees differ. Freeze validates upcaster
/// reachability first, so a half-wired chain (a forgotten middle link) can never reach this type — it fails
/// loudly at freeze.
/// </summary>
internal sealed class FrozenEventSerializer : IEventSerializer
{
    private readonly FrozenDictionary<string, Type> _typeByKind;
    private readonly FrozenDictionary<Type, string> _kindByType;
    private readonly FrozenDictionary<Type, (Type To, Func<IEvent, IEvent?> Convert)> _upcasters;
    private readonly JsonSerializerOptions _options;
    // The frozen maps' three lookups, bound once so no read allocates a delegate.
    private readonly Func<string, Type?> _typeOfKind;
    private readonly Func<Type, string?> _kindOfType;
    private readonly Func<Type, Func<IEvent, IEvent?>?> _upcasterFrom;

    // Snapshots are copied (not aliased) from the registry's live dictionaries under the caller's control —
    // EventKindRegistry.Freeze passes its own maps, and ToFrozenDictionary deep-copies the entries, so the
    // frozen serializer shares no mutable state with the registry it came from.
    internal FrozenEventSerializer(
        IReadOnlyDictionary<string, Type> typeByKind,
        IReadOnlyDictionary<Type, string> kindByType,
        IReadOnlyDictionary<Type, (Type To, Func<IEvent, IEvent?> Convert)> upcasters,
        JsonSerializerOptions options)
    {
        _typeByKind = typeByKind.ToFrozenDictionary(StringComparer.Ordinal);
        _kindByType = kindByType.ToFrozenDictionary();
        _upcasters = upcasters.ToFrozenDictionary();
        _options = options;
        _typeOfKind = kind => _typeByKind.TryGetValue(kind, out var type) ? type : null;
        _kindOfType = type => _kindByType.TryGetValue(type, out var kind) ? kind : null;
        _upcasterFrom = type => _upcasters.TryGetValue(type, out var upcaster) ? upcaster.Convert : null;
    }

    /// <inheritdoc/>
    public string KindOf(IEvent @event) => EventPayloads.KindOf(@event, _kindOfType);

    /// <inheritdoc/>
    [RequiresUnreferencedCode(IEventSerializer.ReflectivePayloadJson)]
    [RequiresDynamicCode(IEventSerializer.ReflectivePayloadJson)]
    public string SerializePayload(IEvent @event) => EventPayloads.SerializePayload(@event, _options);

    /// <inheritdoc/>
    [RequiresUnreferencedCode(IEventSerializer.ReflectivePayloadJson)]
    [RequiresDynamicCode(IEventSerializer.ReflectivePayloadJson)]
    public IEvent DeserializePayload(string kind, string payloadJson) =>
        EventPayloads.DeserializePayload(kind, payloadJson, _options, _typeOfKind, _upcasterFrom);
}
