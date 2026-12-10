using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Metatron.Serialization;

/// <summary>
/// Decides whether a source-generated <see cref="JsonSerializerContext"/> may back an event serializer (Metatron
/// ADR-0055). It reads the generation attributes of the context's type and of each base type below
/// <see cref="JsonSerializerContext"/>, and compares the context's <see cref="JsonSerializerContext.Options"/> with the
/// default options. It builds no type metadata and keeps no state.
/// </summary>
internal static class SourceGenContextCheck
{
    private const string DefaultOptionsRoad =
        "Remove it from [JsonSourceGenerationOptions] and from the JsonSerializerOptions the context is built with, so the " +
        "context has default options. To name a property, put [JsonPropertyName] on it.";

    // Each JsonSerializerOptions property that can change the bytes a serializer writes or the values it reads, with how
    // to read it and the road its refusal message gives. Freeze(JsonSerializerContext) refuses a context whose Options
    // differ from the default options in any of them: a type the context generates in Metadata mode takes the context's
    // options, so no such setting can be left in place. One table, so the check and the message cannot name different
    // settings.
    private static readonly (string Option, Func<JsonSerializerOptions, object?> Read, string Road)[] ComparedSettings =
    [
        // Converters in the attribute reach the context's default Options, and a context built with options carries
        // those options' converters, so the Options are the one place both roads show.
        (nameof(JsonSerializerOptions.Converters), options => options.Converters.Count,
            "Remove them from [JsonSourceGenerationOptions] and from the JsonSerializerOptions the context is built with, " +
            "and put [JsonConverter(typeof(TConverter))] on each type or property they convert instead."),
        (nameof(JsonSerializerOptions.AllowDuplicateProperties), options => options.AllowDuplicateProperties, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.AllowOutOfOrderMetadataProperties), options => options.AllowOutOfOrderMetadataProperties, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.AllowTrailingCommas), options => options.AllowTrailingCommas, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.DefaultIgnoreCondition), options => options.DefaultIgnoreCondition, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.DictionaryKeyPolicy), options => options.DictionaryKeyPolicy, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.Encoder), options => options.Encoder, DefaultOptionsRoad),
#pragma warning disable SYSLIB0020 // The setting is obsolete, yet it still leaves nulls out of the bytes, so the check reads it.
        (nameof(JsonSerializerOptions.IgnoreNullValues), options => options.IgnoreNullValues, DefaultOptionsRoad),
#pragma warning restore SYSLIB0020
        (nameof(JsonSerializerOptions.IgnoreReadOnlyFields), options => options.IgnoreReadOnlyFields, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.IgnoreReadOnlyProperties), options => options.IgnoreReadOnlyProperties, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.IncludeFields), options => options.IncludeFields, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.IndentCharacter), options => options.IndentCharacter, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.IndentSize), options => options.IndentSize, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.MaxDepth), options => options.MaxDepth, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.NewLine), options => options.NewLine, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.NumberHandling), options => options.NumberHandling, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.PreferredObjectCreationHandling), options => options.PreferredObjectCreationHandling, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.PropertyNameCaseInsensitive), options => options.PropertyNameCaseInsensitive, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.PropertyNamingPolicy), options => options.PropertyNamingPolicy, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.ReadCommentHandling), options => options.ReadCommentHandling, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.ReferenceHandler), options => options.ReferenceHandler, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.RespectNullableAnnotations), options => options.RespectNullableAnnotations, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.RespectRequiredConstructorParameters), options => options.RespectRequiredConstructorParameters, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.UnknownTypeHandling), options => options.UnknownTypeHandling, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.UnmappedMemberHandling), options => options.UnmappedMemberHandling, DefaultOptionsRoad),
        (nameof(JsonSerializerOptions.WriteIndented), options => options.WriteIndented, DefaultOptionsRoad),
    ];

    /// <summary>The <see cref="JsonSerializerOptions"/> properties the check compares with the default options.</summary>
    internal static IEnumerable<string> ComparedOptions => ComparedSettings.Select(setting => setting.Option);

    /// <summary>The <see cref="JsonSerializerOptions"/> properties the check leaves out: none of them changes a byte.</summary>
    internal static IEnumerable<string> ExemptOptions { get; } =
    [
        nameof(JsonSerializerOptions.TypeInfoResolver), // the context itself
        nameof(JsonSerializerOptions.TypeInfoResolverChain), // the same resolvers, as a list
        nameof(JsonSerializerOptions.IsReadOnly), // whether the instance can still change, not a setting
        nameof(JsonSerializerOptions.DefaultBufferSize), // the size of the buffers used while writing
    ];

    /// <summary>
    /// Throws when <paramref name="context"/> sets <see cref="JsonSourceGenerationOptionsAttribute.UseStringEnumConverter"/>
    /// to true, else when its <see cref="JsonSerializerContext.Options"/> differ from the default options (the first
    /// property in table order), else when it generates serialization-only code for a
    /// <see cref="JsonSerializableAttribute"/> type.
    /// </summary>
    /// <exception cref="ArgumentException">The context is refused; the message names the setting or the mode and the fix.</exception>
    internal static void RefuseUnfit(JsonSerializerContext context)
    {
        // The string-enum setting lives in the generated metadata, not in the Options, so it is read from the attribute.
        if (GeneratedTypes(context).Any(
                type => type.GetCustomAttribute<JsonSourceGenerationOptionsAttribute>(inherit: false)?.UseStringEnumConverter == true))
        {
            throw new ArgumentException(
                $"The source-generated JsonSerializerContext '{context.GetType().Name}' sets " +
                $"{nameof(JsonSourceGenerationOptionsAttribute.UseStringEnumConverter)} to true in [JsonSourceGenerationOptions], " +
                $"which {nameof(EventKindRegistry.Freeze)}(JsonSerializerContext) refuses because it can make the serializer " +
                $"write bytes {nameof(EventKindRegistry.Freeze)}() does not. Remove it and put " +
                "[JsonConverter(typeof(JsonStringEnumConverter<TEnum>))] on each enum type or enum property instead. For an " +
                "enum type you cannot annotate inside a collection, such as List<DayOfWeek>, put [JsonConverter] with a " +
                "converter for the whole collection type on the property.",
                nameof(context));
        }

        var defaults = EventKindRegistry.DefaultOptions();
        foreach (var (option, read, road) in ComparedSettings)
        {
            if (!Equals(read(context.Options), read(defaults)))
                throw new ArgumentException(
                    $"The source-generated JsonSerializerContext '{context.GetType().Name}' changes {option} from the default " +
                    $"in its {nameof(JsonSerializerContext.Options)}, which {nameof(EventKindRegistry.Freeze)}(JsonSerializerContext) " +
                    "refuses: the context must have default options, because a type it generates can take its settings and " +
                    $"then write bytes {nameof(EventKindRegistry.Freeze)}() does not or read values back wrong. {road}",
                    nameof(context));
        }

        RefuseSerializationOnly(context, nameof(context));
    }

    /// <summary>
    /// Throws when a <see cref="JsonSerializerContext"/> among the type-info resolvers of <paramref name="options"/>
    /// generates serialization-only code for a <see cref="JsonSerializableAttribute"/> type.
    /// </summary>
    /// <exception cref="ArgumentException">A context among the resolvers is serialization-only; the message names it and the fix.</exception>
    internal static void RefuseUnreadable(JsonSerializerOptions options)
    {
        foreach (var context in Contexts(options.TypeInfoResolverChain))
            RefuseSerializationOnly(context, nameof(options));
    }

    // The contexts in a list of resolvers and in each combined resolver it holds, at any depth. A combined resolver from
    // JsonTypeInfoResolver.Combine is itself a list of resolvers: TypeInfoResolver flattens it into the chain, but
    // TypeInfoResolverChain.Add keeps it whole. A context wrapped by WithAddedModifier is a different resolver and is
    // not found.
    private static IEnumerable<JsonSerializerContext> Contexts(IEnumerable<IJsonTypeInfoResolver> resolvers) =>
        resolvers.SelectMany(resolver => resolver switch
        {
            JsonSerializerContext context => [context],
            IEnumerable<IJsonTypeInfoResolver> combined => Contexts(combined),
            _ => [],
        });

    private static void RefuseSerializationOnly(JsonSerializerContext context, string paramName)
    {
        if (GeneratedTypes(context).Any(HasSerializationOnlyRoot))
        {
            throw new ArgumentException(
                $"The source-generated JsonSerializerContext '{context.GetType().Name}' generates serialization-only code " +
                $"({nameof(JsonSourceGenerationMode)}.{nameof(JsonSourceGenerationMode.Serialization)}) for a [JsonSerializable] type, " +
                "so it cannot read that type back, and an event serializer refuses it. Give every [JsonSerializable] " +
                $"of a context that backs an event serializer the {nameof(JsonSourceGenerationMode.Default)} or " +
                $"{nameof(JsonSourceGenerationMode.Metadata)} mode, and keep serialization-only types in another context.",
                paramName);
        }
    }

    // The context's type and each base type below JsonSerializerContext. The generator writes each type's code from
    // that type's own attributes, so an attribute on a derived type changes nothing in the code it inherits.
    private static IEnumerable<Type> GeneratedTypes(JsonSerializerContext context)
    {
        for (var type = context.GetType(); type != typeof(JsonSerializerContext); type = type.BaseType!)
            yield return type;
    }

    // Whether a [JsonSerializable] root declared on this type resolves to exactly Serialization: its own mode when it
    // names one, Default included, else the type's [JsonSourceGenerationOptions] mode. A root declared twice takes its
    // first declaration, as the generator does. JsonSerializableAttribute keeps neither its type nor whether
    // GenerationMode was given, so this is the one place the roots are read as attribute data rather than attributes.
    private static bool HasSerializationOnlyRoot(Type generatedType)
    {
        var contextMode = generatedType.GetCustomAttribute<JsonSourceGenerationOptionsAttribute>(inherit: false)?.GenerationMode
            ?? JsonSourceGenerationMode.Default;
        var judgedRoots = new HashSet<Type>();
        foreach (var root in generatedType.GetCustomAttributesData())
        {
            if (root.AttributeType != typeof(JsonSerializableAttribute) || !judgedRoots.Add((Type)root.ConstructorArguments[0].Value!))
                continue;

            var mode = contextMode;
            foreach (var argument in root.NamedArguments)
            {
                if (argument.MemberName == nameof(JsonSerializableAttribute.GenerationMode))
                    mode = (JsonSourceGenerationMode)(int)argument.TypedValue.Value!;
            }

            if (mode == JsonSourceGenerationMode.Serialization)
                return true;
        }

        return false;
    }
}
