using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Metatron.Serialization;

/// <summary>
/// Registry-based <see cref="IEventSerializer"/> (ADR-0002): (de)serialization keyed by the stable kind via
/// an <see cref="EventKindRegistry"/> rather than <c>[JsonDerivedType]</c>. A payload whose kind is not
/// registered round-trips through <see cref="RawUnknownEvent"/>, preserving the original JSON so the
/// foundation stays forward-compatible with event kinds it has never seen. Payloads are stored and returned
/// verbatim (this serializer never re-canonicalizes them), so deterministic re-recording / payload goldens
/// require the consumer's own payload serialization to be deterministic across runtimes (e.g. source-gen).
/// </summary>
public sealed class EventSerializer : IEventSerializer
{
    private readonly JsonSerializerOptions _options;
    // The registry's three lookups, bound once so no read allocates a delegate. They read the registry live, so
    // later registration is seen (and a registry shared across threads must not be mutated; see Freeze).
    private readonly Func<string, Type?> _typeOfKind;
    private readonly Func<Type, string?> _kindOfType;
    private readonly Func<Type, Func<IEvent, IEvent?>?> _upcasterFrom;

    /// <summary>
    /// Creates a serializer over <paramref name="registry"/>, optionally with custom <paramref name="options"/>. The
    /// serializer keeps a copy of <paramref name="options"/>, so a change made to them after this call does not reach it.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="registry"/> is null.</exception>
    /// <exception cref="ArgumentException">A <see cref="JsonSerializerContext"/> in the
    /// <see cref="JsonSerializerOptions.TypeInfoResolverChain"/> of <paramref name="options"/>, or in a combined resolver
    /// it holds, has a <c>[JsonSerializable]</c> type that resolves to <see cref="JsonSourceGenerationMode.Serialization"/>.</exception>
    public EventSerializer(EventKindRegistry registry, JsonSerializerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _options = EventKindRegistry.KeptOptions(options);
        _typeOfKind = kind => registry.TryGetType(kind, out var type) ? type : null;
        _kindOfType = type => registry.TryGetKind(type, out var kind) ? kind : null;
        _upcasterFrom = registry.UpcasterFrom;
    }

    /// <summary>
    /// The first-class trim/AOT-safe serializer (Metatron ADR-0055): builds an immutable, validated serializer
    /// over <paramref name="registry"/> whose payload (de)serialization resolves through the source-generated
    /// <paramref name="context"/> instead of runtime reflection — the path a trimmed / NativeAOT / IL2CPP consumer
    /// uses (no <c>JsonSerializerOptions</c> plumbing required). It fails fast if <paramref name="context"/> does
    /// not cover every registered kind, and validates the upcaster chains, via
    /// <see cref="EventKindRegistry.Freeze(JsonSerializerContext)"/>. The reflective
    /// <see cref="EventSerializer(EventKindRegistry, JsonSerializerOptions)"/> constructor remains the non-AOT
    /// fallback for consumers that ship no source-generated context.
    /// </summary>
    /// <param name="registry">The fully-wired registry of kinds, revisions, and upcasters.</param>
    /// <param name="context">The source-generated <c>JsonSerializerContext</c> covering every registered event type.</param>
    /// <returns>A validated, immutable, thread-safe serializer resolving payloads via <paramref name="context"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="registry"/> or <paramref name="context"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The context misses a registered kind, or an upcaster chain dead-ends.</exception>
    /// <exception cref="ArgumentException"><see cref="EventKindRegistry.Freeze(JsonSerializerContext)"/> refuses the
    /// context's generation settings.</exception>
    public static IEventSerializer SourceGenerated(EventKindRegistry registry, JsonSerializerContext context)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return registry.Freeze(context);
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
