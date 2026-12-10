using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Metatron.Serialization;

/// <summary>
/// Bidirectional map between stable <c>kind</c> strings and consumer CLR event types. This is the registry
/// behind ADR-0002's serialization decision: polymorphism keyed by the stable kind, NOT
/// <c>[JsonDerivedType]</c>, so Metatron never has to know a consumer's event subtypes at compile time.
/// Registration is one-time and rejects conflicting mappings. Event evolution (ADR-0010) rides on the
/// same map: a retired kind keeps reading via <see cref="RegisterRevision{TEvent}"/>, and
/// <see cref="RegisterUpcaster{TFrom,TTo}"/> chains upgrade old shapes to the current one on read.
/// </summary>
public sealed class EventKindRegistry
{
    private readonly Dictionary<string, Type> _typeByKind = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, string> _kindByType = new();
    // Convert is typed nullable: a consumer-supplied converter can return null at runtime, and the chain
    // turns that into a loud error instead of propagating it.
    private readonly Dictionary<Type, (Type To, Func<IEvent, IEvent?> Convert)> _upcasters = new();

    /// <summary>Registers <typeparamref name="TEvent"/> under the stable <paramref name="kind"/>.</summary>
    /// <returns>This registry, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="kind"/> is null or empty, or a different mapping
    /// already exists for the kind or the type. A whitespace-only kind registers, but no writer accepts it, so it
    /// can never be appended.</exception>
    public EventKindRegistry Register<TEvent>(string kind) where TEvent : IEvent
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);
        var type = typeof(TEvent);
        if (_typeByKind.TryGetValue(kind, out var existingType) && (existingType != type))
            throw new ArgumentException($"Kind '{kind}' is already registered to {existingType}.", nameof(kind));
        if (_kindByType.TryGetValue(type, out var existingKind) && !string.Equals(existingKind, kind, StringComparison.Ordinal))
            throw new ArgumentException($"Type {type} is already registered under kind '{existingKind}'.", nameof(kind));

        _typeByKind[kind] = type;
        _kindByType[type] = kind;
        return this;
    }

    /// <summary>
    /// Registers <typeparamref name="TEvent"/> as the <b>current</b> type for <paramref name="kind"/> — the shape
    /// appends write and the final shape reads produce (Metatron ADR-0010). Identical to
    /// <see cref="Register{TEvent}"/>; the explicit name pairs with <see cref="RegisterRevision{TEvent}"/>
    /// when a kind has history, and matches the migration path of consumers with existing registries.
    /// </summary>
    /// <returns>This registry, for chaining.</returns>
    public EventKindRegistry RegisterCurrent<TEvent>(string kind) where TEvent : IEvent => Register<TEvent>(kind);

    /// <summary>
    /// Registers <typeparamref name="TEvent"/> as a <b>historical</b> revision: the deserialization target for
    /// <paramref name="kind"/>, a retired kind string (published kinds are forever — an evolved shape gets a
    /// new suffixed kind and the old one keeps reading; Metatron ADR-0001/ADR-0010). Read-only: no reverse
    /// mapping is added, so serializing or appending a revision instance fails loudly instead of silently
    /// resurrecting a retired kind. Pair with <see cref="RegisterUpcaster{TFrom,TTo}"/> so reads surface the
    /// current shape.
    /// </summary>
    /// <returns>This registry, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="kind"/> is null or empty, or a different type is
    /// already registered for the kind.</exception>
    public EventKindRegistry RegisterRevision<TEvent>(string kind) where TEvent : IEvent
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);
        var type = typeof(TEvent);
        if (_typeByKind.TryGetValue(kind, out var existingType) && (existingType != type))
            throw new ArgumentException($"Kind '{kind}' is already registered to {existingType}.", nameof(kind));

        _typeByKind[kind] = type;
        return this;
    }

    /// <summary>
    /// Registers a pure converter that upgrades <typeparamref name="TFrom"/> events to
    /// <typeparamref name="TTo"/> on read (Metatron ADR-0010). Converters chain automatically
    /// (oldest shape → … → current) after deserialization; stored payloads are never rewritten by this
    /// mechanism (rewrites stay behind the ADR-0007 maintenance door). A source type takes one upcaster: a
    /// second one from it, a self-mapping and a cycle are rejected at registration. The converter must be deterministic:
    /// replay through upcasters is part of the replay-oracle surface.
    /// </summary>
    /// <returns>This registry, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="upcaster"/> is null.</exception>
    /// <exception cref="ArgumentException">The mapping is a self-mapping, <typeparamref name="TFrom"/> already has an
    /// upcaster (whatever its target), or the mapping would create a cycle. A refused call leaves the registry unchanged.</exception>
    public EventKindRegistry RegisterUpcaster<TFrom, TTo>(Func<TFrom, TTo> upcaster)
        where TFrom : IEvent
        where TTo : IEvent
    {
        ArgumentNullException.ThrowIfNull(upcaster);
        var from = typeof(TFrom);
        var to = typeof(TTo);
        if (from == to)
            throw new ArgumentException($"An upcaster cannot map {from} to itself.", nameof(upcaster));
        if (_upcasters.TryGetValue(from, out var existing))
            throw new ArgumentException(
                $"An upcaster from {from} to {existing.To} is already registered; a source type takes one upcaster.", nameof(upcaster));

        // Reject cycles at registration: if walking the existing chain from TTo ever reaches TFrom, adding
        // this edge would make reads loop forever. The existing graph is an acyclic set of chains (this
        // guard ran for every prior edge), so the walk terminates.
        for (var cursor = to; _upcasters.TryGetValue(cursor, out var next); cursor = next.To)
        {
            if (next.To == from)
                throw new ArgumentException($"An upcaster from {from} to {to} would create a cycle.", nameof(upcaster));
        }

        // Every refusal above runs before this, the only write, so a refused call leaves the map as it was.
        _upcasters.Add(from, (to, e => upcaster((TFrom)e)));
        return this;
    }

    /// <summary>
    /// Validates the upcaster chains (see <see cref="Validate"/>) and returns an <b>immutable, thread-safe</b>
    /// <see cref="IEventSerializer"/> over a frozen snapshot of this registry (Metatron ADR-0034). This is the
    /// recommended way to obtain a serializer for production: it makes the opt-in
    /// <see cref="Validate"/> step mandatory (a half-wired chain fails loudly here, not as corrupt reads later)
    /// and the returned serializer cannot be affected by later registration on this registry, nor corrupted by
    /// concurrent reads — unlike a plain <see cref="EventSerializer"/>, which reads this registry live and so
    /// must not be mutated once shared across threads. Wire the registry fully, then freeze once at startup.
    /// </summary>
    /// <param name="options">Optional JSON options for the serializer (e.g. a source-generated
    /// <c>TypeInfoResolver</c> for trimmed/AOT consumers); defaults to <see cref="JsonSerializerDefaults.General"/>. The
    /// serializer keeps a copy, so a change made to <paramref name="options"/> after this call does not reach it.</param>
    /// <returns>A validated, immutable, thread-safe serializer over a snapshot of this registry.</returns>
    /// <exception cref="InvalidOperationException">An upcaster chain dead-ends at a non-current type — the
    /// message names the missing edge (same diagnostic as <see cref="Validate"/>).</exception>
    /// <exception cref="ArgumentException">A <see cref="JsonSerializerContext"/> in the
    /// <see cref="JsonSerializerOptions.TypeInfoResolverChain"/> of <paramref name="options"/>, or in a combined resolver
    /// it holds, has a <c>[JsonSerializable]</c> type that resolves to <see cref="JsonSourceGenerationMode.Serialization"/>.</exception>
    public IEventSerializer Freeze(JsonSerializerOptions? options = null)
    {
        var kept = KeptOptions(options);
        Validate();
        return new FrozenEventSerializer(
            _typeByKind,
            _kindByType,
            _upcasters,
            kept);
    }

    /// <summary>
    /// The first-class trim/AOT-safe freeze (Metatron ADR-0055): validates the upcaster chains (<see cref="Validate"/>)
    /// AND that the source-generated <paramref name="context"/> covers every registered kind, then returns the
    /// validated, immutable, thread-safe serializer with payload (de)serialization resolved through
    /// <paramref name="context"/> instead of runtime reflection. This is the path a trimmed / NativeAOT / IL2CPP
    /// consumer uses: wire the registry, then <c>Freeze(MyJsonContext.Default)</c>. It fails fast — a kind whose
    /// type the context does not cover throws here (naming the kind→type), turning a runtime
    /// <see cref="NotSupportedException"/> on the first read of that kind in a trimmed binary into a clear
    /// startup error. The reflective <see cref="EventSerializer"/> / <see cref="Freeze(JsonSerializerOptions)"/>
    /// path remains the non-AOT fallback for consumers that ship no context.
    /// </summary>
    /// <param name="context">The source-generated <c>JsonSerializerContext</c> covering every registered event
    /// type — each current kind and every <see cref="RegisterRevision{TEvent}"/> revision type (ADR-0010).</param>
    /// <remarks>The serializer uses the options <see cref="Freeze(JsonSerializerOptions)"/> uses by default
    /// (<see cref="JsonSerializerDefaults.General"/>) with <paramref name="context"/> as their type-info resolver. The
    /// context must have default options: a type it generates in Metadata mode takes the context's own options, so a
    /// setting there could change the bytes written or the values read back. A context whose
    /// <see cref="JsonSerializerContext.Options"/> differ from the default options in any setting that reaches the bytes
    /// (a naming policy, a dictionary key policy, number handling, reference handling, converters and the like), or that
    /// sets <see cref="JsonSourceGenerationOptionsAttribute.UseStringEnumConverter"/> to true, is refused. Name a property
    /// with <c>[JsonPropertyName]</c>, and put <c>[JsonConverter]</c> on an enum or converted type or property,
    /// instead.</remarks>
    /// <returns>A validated, immutable, thread-safe serializer resolving payloads via <paramref name="context"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The context does not cover a registered kind, or an upcaster
    /// chain dead-ends at a non-current type (see <see cref="Validate"/>).</exception>
    /// <exception cref="ArgumentException">The context, or a base type of it, sets
    /// <see cref="JsonSourceGenerationOptionsAttribute.UseStringEnumConverter"/> to true; its
    /// <see cref="JsonSerializerContext.Options"/> differ from the default options in a setting that reaches the bytes,
    /// <see cref="JsonSerializerOptions.Converters"/> included, whether set by
    /// <c>[JsonSourceGenerationOptions]</c> or by the options it was built with; or one of its <c>[JsonSerializable]</c>
    /// types resolves to <see cref="JsonSourceGenerationMode.Serialization"/>. The coverage check runs first.</exception>
    public IEventSerializer Freeze(JsonSerializerContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ValidateSourceGenCoverage(context);
        SourceGenContextCheck.RefuseUnfit(context);
        // The frozen serializer resolves payload types through the source-gen context's metadata, never reflection.
        return Freeze(DefaultOptions(context));
    }

    // The options both Freeze overloads and the EventSerializer constructor build when the caller gives none: General
    // defaults, with an optional type-info resolver (the source-generated context). A fresh instance per call, because a
    // serializer keeps it.
    internal static JsonSerializerOptions DefaultOptions(IJsonTypeInfoResolver? resolver = null) =>
        new(JsonSerializerDefaults.General) { TypeInfoResolver = resolver };

    // The options a serializer keeps: the default options when the caller gives none, else a copy of the caller's,
    // checked for a serialization-only context among its resolvers. The copy is the serializer's own, so a change the
    // caller makes to its instance later, such as a resolver set after this call, cannot reach the serializer. A copy,
    // not MakeReadOnly on the caller's instance: options with no resolver can be made read-only only by filling in the
    // reflection resolver, which trimmed and NativeAOT callers must not get.
    internal static JsonSerializerOptions KeptOptions(JsonSerializerOptions? options)
    {
        if (options is null)
            return DefaultOptions();

        var kept = new JsonSerializerOptions(options);
        SourceGenContextCheck.RefuseUnreadable(kept);
        return kept;
    }

    // Verifies the source-generated context (ADR-0055) provides metadata for every type the registry can
    // deserialize — currents and revisions, since a retired kind still reads (ADR-0010). GetTypeInfo returns
    // null for an uncovered type; that would otherwise surface only as a NotSupportedException the first time
    // the kind is read in a trimmed/AOT binary, so failing at freeze gives a clear, actionable startup error
    // naming the exact missing kind and type.
    private void ValidateSourceGenCoverage(JsonSerializerContext context)
    {
        foreach (var (kind, type) in _typeByKind)
        {
            if (context.GetTypeInfo(type) is null)
                throw new InvalidOperationException(
                    $"The source-generated JsonSerializerContext '{context.GetType().Name}' has no metadata for " +
                    $"kind '{kind}' (type {type}), so a trimmed or NativeAOT consumer would fail at runtime when it " +
                    $"reads that kind. Add [JsonSerializable(typeof({type.Name}))] to the context and regenerate. It " +
                    "must cover EVERY registered kind, current shapes AND revision types (Metatron ADR-0055 / ADR-0010).");
        }
    }

    /// <summary>Looks up the CLR type registered for <paramref name="kind"/>.</summary>
    public bool TryGetType(string kind, [NotNullWhen(true)] out Type? type) => _typeByKind.TryGetValue(kind, out type);

    /// <summary>Looks up the stable kind registered for <paramref name="type"/>.</summary>
    public bool TryGetKind(Type type, [NotNullWhen(true)] out string? kind) => _kindByType.TryGetValue(type, out kind);

    /// <summary>
    /// Verifies that every registered event type can reach a <b>current</b> type (an append target registered via
    /// <see cref="Register{TEvent}"/>/<see cref="RegisterCurrent{TEvent}"/>) by following the upcaster chain
    /// (Metatron ADR-0010). Catches the silent-dead-end bug: registering a <see cref="RegisterRevision{TEvent}"/>
    /// and a partial upcaster chain but forgetting a middle link leaves the read-time upcaster chain stopping
    /// at an intermediate shape — wrong type, no error. Call this once after wiring the registry (e.g. at
    /// startup) so a missing link fails loudly then, not as corrupt reads later. A registry with no revisions
    /// or upcasters always passes (every type is its own current terminal).
    /// </summary>
    /// <exception cref="InvalidOperationException">Some registered type's upcaster chain dead-ends at a
    /// non-current type — the message names that dead-end type and the chain origin so the missing
    /// <c>RegisterUpcaster</c> link is obvious.</exception>
    public void Validate()
    {
        // Current types are exactly those with a forward (type → kind) mapping — what an append produces and a
        // completed chain must land on. Revisions are read-only (no reverse mapping), so they are not here.
        // The walk is finite: RegisterUpcaster rejects cycles, so the upcaster graph is an acyclic set of
        // chains and following one always terminates at a type with no outgoing converter.
        foreach (var origin in TypesToValidate())
        {
            var terminal = origin;
            while (_upcasters.TryGetValue(terminal, out var next))
                terminal = next.To;

            if (!_kindByType.ContainsKey(terminal))
            {
                // The walk stopped at a type that is not an append target. Either a chain link is missing
                // (the common case — a forgotten RegisterUpcaster from `terminal` onward) or `terminal` was
                // never registered as current. Name both ends so the fix is unambiguous.
                var via = terminal == origin
                    ? $"type {origin} has no upcaster to a current type and is not itself a current (append) type"
                    : $"the upcaster chain from {origin} dead-ends at {terminal}, which has no further upcaster and is not a current (append) type";
                throw new InvalidOperationException(
                    $"Upcaster chain is unreachable: {via}. Register the missing RegisterUpcaster link out of " +
                    $"{terminal} (or register {terminal} as the current type via RegisterCurrent). See Metatron ADR-0010.");
            }
        }
    }

    // Every type the registry knows that must reach a current shape: each type registered under a kind
    // (currents and revisions, via _typeByKind's values) plus any upcaster source (defensively, in case a
    // consumer wired an upcaster from a type it never registered under a kind). Deduplicated so a type shared
    // by both is walked once.
    private IEnumerable<Type> TypesToValidate()
    {
        var seen = new HashSet<Type>();
        foreach (var type in _typeByKind.Values)
            if (seen.Add(type))
                yield return type;
        foreach (var from in _upcasters.Keys)
            if (seen.Add(from))
                yield return from;
    }

    // The upcaster registered out of `type`, or null when `type` is a terminal (current) shape. The read path
    // follows these links until it reaches a terminal; see EventPayloads.ApplyUpcasters.
    internal Func<IEvent, IEvent?>? UpcasterFrom(Type type) =>
        _upcasters.TryGetValue(type, out var upcaster) ? upcaster.Convert : null;
}
