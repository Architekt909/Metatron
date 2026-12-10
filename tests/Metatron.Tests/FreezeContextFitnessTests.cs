using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Metatron.Serialization;

namespace Metatron.Tests;

/// <summary>
/// Which source-generated contexts <see cref="EventKindRegistry.Freeze(JsonSerializerContext)"/> and
/// <see cref="EventSerializer.SourceGenerated"/> accept, and how many upcasters
/// <see cref="EventKindRegistry.RegisterUpcaster{TFrom,TTo}"/> takes from one source type. The facts compare the payload
/// bytes of <see cref="EventKindRegistry.Freeze(JsonSerializerContext)"/> with those of
/// <see cref="EventKindRegistry.Freeze(JsonSerializerOptions)"/>; none types them.
/// </summary>
public sealed partial class FreezeContextFitnessTests
{
    // ─── Events and contexts: settings ──────────────────────────────────────────────────────────────

    internal enum Shade
    {
        Dawn = 1,
        Dusk,
    }

    internal sealed record ShadePicked(Shade Choice) : IEvent;

    internal sealed record UncoveredNote(int N) : IEvent;

    // The setting R01 expects refused.
    [JsonSourceGenerationOptions(UseStringEnumConverter = true)]
    [JsonSerializable(typeof(ShadePicked))]
    internal sealed partial class EnumNamesContext : JsonSerializerContext;

    // The road the refusal names: a converter on the enum type itself.
    [JsonConverter(typeof(JsonStringEnumConverter<Tide>))]
    internal enum Tide
    {
        Ebb = 1,
        Flood,
    }

    internal sealed record TideTurned(Tide Tide) : IEvent;

    [JsonSerializable(typeof(TideTurned))]
    internal sealed partial class AttributedEnumContext : JsonSerializerContext;

    internal enum Phase
    {
        Waxing = 1,
        Waning,
    }

    internal sealed record PhaseObserved(Phase Phase) : IEvent;

    // The converter sits in the context's options, not on the enum.
    [JsonSourceGenerationOptions(Converters = [typeof(JsonStringEnumConverter<Phase>)])]
    [JsonSerializable(typeof(PhaseObserved))]
    internal sealed partial class OptionsConverterContext : JsonSerializerContext;

    // One member per setting below: a null, a number, a dictionary, a read-only property and a public field.
    internal sealed record DroppedSettingsProbe(string? Note, int Count, IReadOnlyDictionary<string, int> TallyByName) : IEvent
    {
        public int DoubledCount => Count * 2;

        public int Bonus;
    }

    // Settings R05 expects Freeze(context) to refuse: none of them is a default option.
    [JsonSourceGenerationOptions(
        JsonSerializerDefaults.Web,
        PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
        DictionaryKeyPolicy = JsonKnownNamingPolicy.KebabCaseUpper,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.WriteAsString,
        IgnoreReadOnlyProperties = true,
        IncludeFields = true,
        WriteIndented = true)]
    [JsonSerializable(typeof(DroppedSettingsProbe))]
    internal sealed partial class DroppedSettingsContext : JsonSerializerContext;

    // ─── Events and contexts: generation modes ──────────────────────────────────────────────────────

    internal sealed record ModeProbe(string Text, int Count) : IEvent;

    internal sealed record OutboundReport(string Text);

    internal sealed record Waypoint(string Name, int Order);

    internal sealed record RouteCharted(Waypoint Start, IReadOnlyList<Waypoint> Stops) : IEvent;

    // The context sets Serialization; the root sets no mode.
    [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Serialization)]
    [JsonSerializable(typeof(ModeProbe))]
    internal sealed partial class WriteOnlyContextMode : JsonSerializerContext;

    [JsonSerializable(typeof(ModeProbe), GenerationMode = JsonSourceGenerationMode.Serialization)]
    internal sealed partial class WriteOnlyRootMode : JsonSerializerContext;

    [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
    [JsonSerializable(typeof(ModeProbe))]
    internal sealed partial class MetadataContextMode : JsonSerializerContext;

    [JsonSerializable(typeof(ModeProbe))]
    internal sealed partial class DefaultMode : JsonSerializerContext;

    [JsonSerializable(typeof(ModeProbe), GenerationMode = JsonSourceGenerationMode.Metadata | JsonSourceGenerationMode.Serialization)]
    internal sealed partial class BothModesRoot : JsonSerializerContext;

    // The root sets Metadata; the context sets Serialization.
    [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Serialization)]
    [JsonSerializable(typeof(ModeProbe), GenerationMode = JsonSourceGenerationMode.Metadata)]
    internal sealed partial class MetadataRootUnderWriteOnlyContext : JsonSerializerContext;

    // Waypoint and the list of waypoints have no [JsonSerializable] of their own.
    [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Serialization)]
    [JsonSerializable(typeof(RouteCharted), GenerationMode = JsonSourceGenerationMode.Metadata)]
    internal sealed partial class NestedTypesUnderMetadataRoot : JsonSerializerContext;

    // The event's root has read metadata; the second root, a type no kind maps to, has none.
    [JsonSerializable(typeof(ModeProbe))]
    [JsonSerializable(typeof(OutboundReport), GenerationMode = JsonSourceGenerationMode.Serialization)]
    internal sealed partial class EventBesideWriteOnlyRoot : JsonSerializerContext;

    // Both refusals apply to this context.
    [JsonSourceGenerationOptions(UseStringEnumConverter = true)]
    [JsonSerializable(typeof(ShadePicked))]
    [JsonSerializable(typeof(OutboundReport), GenerationMode = JsonSourceGenerationMode.Serialization)]
    internal sealed partial class EnumNamesBesideWriteOnlyRoot : JsonSerializerContext;

    // The root names Default explicitly; the context sets Serialization.
    [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Serialization)]
    [JsonSerializable(typeof(ModeProbe), GenerationMode = JsonSourceGenerationMode.Default)]
    internal sealed partial class ExplicitDefaultRootUnderWriteOnlyContext : JsonSerializerContext;

    // One root declared twice: Metadata first, Serialization second.
    [JsonSerializable(typeof(ModeProbe), GenerationMode = JsonSourceGenerationMode.Metadata)]
    [JsonSerializable(typeof(ModeProbe), GenerationMode = JsonSourceGenerationMode.Serialization)]
    internal sealed partial class MetadataThenWriteOnlyRoot : JsonSerializerContext;

    // Each base below is a generated context; the subclass adds an empty [JsonSourceGenerationOptions] and no root.
    [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Serialization)]
    [JsonSerializable(typeof(ModeProbe))]
    internal partial class WriteOnlyBaseContext : JsonSerializerContext;

    [JsonSourceGenerationOptions]
    internal sealed class WriteOnlyBaseBehindEmptyOptions : WriteOnlyBaseContext;

    [JsonSourceGenerationOptions(UseStringEnumConverter = true)]
    [JsonSerializable(typeof(ShadePicked))]
    internal partial class EnumNamesBaseContext : JsonSerializerContext;

    [JsonSourceGenerationOptions]
    internal sealed class EnumNamesBaseBehindEmptyOptions : EnumNamesBaseContext;

    internal enum Signal
    {
        Off = 1,
        On,
    }

    internal sealed record SignalSent(Signal Value) : IEvent;

    // No [JsonSourceGenerationOptions]: R15 passes the converter through the constructor's options.
    [JsonSerializable(typeof(SignalSent))]
    internal sealed partial class SignalContext : JsonSerializerContext;

    internal sealed record TagBag(IReadOnlyDictionary<string, int> Tags);

    internal sealed record TagsFiled(TagBag Bag) : IEvent;

    // The dictionary sits in a Metadata-mode child of the event.
    [JsonSourceGenerationOptions(DictionaryKeyPolicy = JsonKnownNamingPolicy.CamelCase)]
    [JsonSerializable(typeof(TagsFiled))]
    [JsonSerializable(typeof(TagBag), GenerationMode = JsonSourceGenerationMode.Metadata)]
    internal sealed partial class CamelCaseKeysContext : JsonSerializerContext;

    internal sealed record CountTaken(int? Count) : IEvent;

    [JsonSourceGenerationOptions(NumberHandling = JsonNumberHandling.WriteAsString)]
    [JsonSerializable(typeof(CountTaken))]
    internal sealed partial class NumbersAsStringsContext : JsonSerializerContext;

    internal sealed record Reading(int InnerValue);

    internal sealed record ReadingTaken(Reading Reading) : IEvent;

    // No [JsonSourceGenerationOptions]: R20 builds it with the options of each row.
    [JsonSerializable(typeof(ReadingTaken))]
    [JsonSerializable(typeof(Reading), GenerationMode = JsonSourceGenerationMode.Metadata)]
    internal sealed partial class MetadataChildContext : JsonSerializerContext;

    // The rows of R20, by the setting each one changes.
    public static TheoryData<string> ByteChangingOptions => new()
    {
        nameof(JsonSerializerOptions.DictionaryKeyPolicy),
        nameof(JsonSerializerOptions.NumberHandling),
        nameof(JsonSerializerDefaults.Web),
        nameof(JsonSerializerOptions.ReferenceHandler),
    };

    private sealed record ByteChangingRow(EventKindRegistry Registry, JsonSerializerContext Context, IEvent Sample, string[] Settings);

    // The rows of R06 and R07, by the context's type name.
    private static readonly JsonSerializerContext[] ModeContexts =
    [
        WriteOnlyContextMode.Default,
        WriteOnlyRootMode.Default,
        MetadataContextMode.Default,
        DefaultMode.Default,
        BothModesRoot.Default,
        MetadataRootUnderWriteOnlyContext.Default,
        ExplicitDefaultRootUnderWriteOnlyContext.Default,
        MetadataThenWriteOnlyRoot.Default,
    ];

    public static TheoryData<string> ReadlessModeContexts => new()
    {
        nameof(WriteOnlyContextMode),
        nameof(WriteOnlyRootMode),
    };

    public static TheoryData<string> ReadableModeContexts => new()
    {
        nameof(MetadataContextMode),
        nameof(DefaultMode),
        nameof(BothModesRoot),
        nameof(MetadataRootUnderWriteOnlyContext),
        nameof(ExplicitDefaultRootUnderWriteOnlyContext),
        nameof(MetadataThenWriteOnlyRoot),
    };

    // ─── Events: upcasters ──────────────────────────────────────────────────────────────────────────

    internal sealed record DraftV1(string Text) : IEvent;

    internal sealed record DraftV2(string Text, string Source) : IEvent;

    internal sealed record DraftV3(string Text, string Source, int Revision) : IEvent;

    // ─── Settings ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void R01_a_context_that_sets_UseStringEnumConverter_is_refused_at_both_doors_naming_the_setting()
    {
        var registry = new EventKindRegistry().Register<ShadePicked>("shade.picked.v1");

        ShouldRefuseEnumNames(() => registry.Freeze(EnumNamesContext.Default), EnumNamesContext.Default);
        ShouldRefuseEnumNames(() => EventSerializer.SourceGenerated(registry, EnumNamesContext.Default), EnumNamesContext.Default);
    }

    [Fact]
    public void R02_a_context_that_misses_a_kind_gets_the_coverage_error_before_its_setting_is_judged()
    {
        const string uncoveredKind = "uncovered.note.v1";
        var registry = new EventKindRegistry()
            .Register<ShadePicked>("shade.picked.v1")
            .Register<UncoveredNote>(uncoveredKind);

        var freeze = () => registry.Freeze(EnumNamesContext.Default);

        freeze.Should().ThrowExactly<InvalidOperationException>()
            .Which.Message.Should().Contain(uncoveredKind).And.Contain(nameof(EnumNamesContext));
    }

    [Fact]
    public void R03_an_enum_that_carries_its_own_string_converter_writes_the_same_bytes_through_a_context()
    {
        const string kind = "tide.turned.v1";
        var registry = new EventKindRegistry().Register<TideTurned>(kind);
        var turned = new TideTurned(Tide.Flood);

        var throughContext = registry.Freeze(AttributedEnumContext.Default).SerializePayload(turned);

        throughContext.Should().Be(registry.Freeze().SerializePayload(turned))
            .And.Contain(nameof(Tide.Flood), "the attribute writes the enum by name on both paths");
        registry.Freeze().DeserializePayload(kind, throughContext).Should().Be(turned);
    }

    [Fact]
    public void R04_a_converter_in_the_context_options_is_refused_by_name_or_writes_the_reflective_bytes()
    {
        var registry = new EventKindRegistry().Register<PhaseObserved>("phase.observed.v1");

        ShouldRefuseOrWriteTheReflectiveBytes(
            registry, OptionsConverterContext.Default, new PhaseObserved(Phase.Waning), nameof(JsonSourceGenerationOptionsAttribute.Converters));
    }

    // The contract changed from "Freeze(context) drops these settings" to "the context must have default options"
    // (batch 11 ruling): a type generated in Metadata mode takes its context's options, so no setting is safely dropped.
    [Fact]
    public void R05_a_context_whose_options_are_not_the_default_options_is_refused_by_name()
    {
        var registry = new EventKindRegistry().Register<DroppedSettingsProbe>("dropped.settings.v1");

        var freeze = () => registry.Freeze(DroppedSettingsContext.Default);

        freeze.Should().ThrowExactly<ArgumentException>()
            .WithParameterName("context")
            .Which.Message.Should()
            .ContainAny(
                nameof(JsonSerializerOptions.PropertyNamingPolicy),
                nameof(JsonSerializerOptions.PropertyNameCaseInsensitive),
                nameof(JsonSerializerOptions.DictionaryKeyPolicy),
                nameof(JsonSerializerOptions.DefaultIgnoreCondition),
                nameof(JsonSerializerOptions.NumberHandling),
                nameof(JsonSerializerOptions.IgnoreReadOnlyProperties),
                nameof(JsonSerializerOptions.IncludeFields),
                nameof(JsonSerializerOptions.WriteIndented))
            .And.Contain(nameof(DroppedSettingsContext));
    }

    // ─── Generation modes ───────────────────────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(ReadlessModeContexts))]
    public void R06_a_context_whose_root_resolves_to_serialization_only_is_refused_at_freeze(string contextName)
    {
        var context = ModeContext(contextName);
        var registry = new EventKindRegistry().Register<ModeProbe>("mode.probe.v1");

        ShouldRefuseWriteOnly(() => registry.Freeze(context), context);
    }

    [Theory]
    [MemberData(nameof(ReadableModeContexts))]
    public void R07_a_context_whose_every_root_has_read_metadata_is_accepted_and_round_trips(string contextName)
    {
        const string kind = "mode.probe.v1";
        var serializer = new EventKindRegistry().Register<ModeProbe>(kind).Freeze(ModeContext(contextName));
        var probe = new ModeProbe("ledger", 5);

        serializer.DeserializePayload(kind, serializer.SerializePayload(probe)).Should().Be(probe);
    }

    [Fact]
    public void R08_types_reached_from_a_metadata_root_read_back_under_a_serialization_only_context()
    {
        // The premise of the mode rule: a type with no [JsonSerializable] of its own reads back through the Metadata root
        // that reaches it, whatever the context's mode.
        const string kind = "route.charted.v1";
        var serializer = new EventKindRegistry().Register<RouteCharted>(kind).Freeze(NestedTypesUnderMetadataRoot.Default);
        var route = new RouteCharted(new Waypoint("harbour", 0), [new Waypoint("reef", 1), new Waypoint("cape", 2)]);

        serializer.DeserializePayload(kind, serializer.SerializePayload(route)).Should().BeOfType<RouteCharted>()
            .Which.Should().BeEquivalentTo(route, options => options.ComparingByMembers<RouteCharted>());
    }

    [Fact]
    public void R09_a_serialization_only_root_beside_the_events_is_refused_and_the_message_points_to_another_context()
    {
        var registry = new EventKindRegistry().Register<ModeProbe>("mode.probe.v1");

        ShouldRefuseWriteOnly(() => registry.Freeze(EventBesideWriteOnlyRoot.Default), EventBesideWriteOnlyRoot.Default);
    }

    // ─── One upcaster per source type ───────────────────────────────────────────────────────────────

    [Fact]
    public void R10_a_second_upcaster_to_the_same_target_is_refused_naming_the_source_and_the_registered_target()
    {
        var registry = new EventKindRegistry()
            .RegisterUpcaster<DraftV1, DraftV2>(v1 => new DraftV2(v1.Text, "first"));

        var second = () => registry.RegisterUpcaster<DraftV1, DraftV2>(v1 => new DraftV2(v1.Text, "second"));

        ShouldRefuseSecondUpcaster(second, typeof(DraftV1), typeof(DraftV2));
    }

    [Fact]
    public void R11_the_same_upcaster_instance_registered_twice_is_refused()
    {
        Func<DraftV1, DraftV2> upcaster = v1 => new DraftV2(v1.Text, "only");
        var registry = new EventKindRegistry().RegisterUpcaster(upcaster);

        var again = () => registry.RegisterUpcaster(upcaster);

        ShouldRefuseSecondUpcaster(again, typeof(DraftV1), typeof(DraftV2));
    }

    [Fact]
    public void R12_after_a_refused_second_upcaster_the_first_one_upcasts_on_every_read_path()
    {
        Func<DraftV1, DraftV2> first = v1 => new DraftV2(v1.Text, "first");
        var registry = new EventKindRegistry()
            .RegisterCurrent<DraftV2>("draft.v2")
            .RegisterRevision<DraftV1>("draft.v1")
            .RegisterUpcaster(first);
        var live = new EventSerializer(registry);
        var stored = new DraftV1("margin note");
        var storedPayload = new EventKindRegistry().Register<DraftV1>("draft.v1").Freeze().SerializePayload(stored);

        // R10 asserts the refusal; this fact asserts what the registry holds after it.
        _ = Record.Exception(() => registry.RegisterUpcaster<DraftV1, DraftV2>(v1 => new DraftV2(v1.Text, "second")));

        registry.Invoking(r => r.Validate()).Should().NotThrow();
        registry.Freeze().DeserializePayload("draft.v1", storedPayload).Should().Be(first(stored), "the frozen read uses the first upcaster");
        live.DeserializePayload("draft.v1", storedPayload).Should().Be(first(stored), "the live read uses the first upcaster");
    }

    [Fact]
    public void R13_a_second_upcaster_to_another_target_is_refused_naming_the_registered_target()
    {
        var registry = new EventKindRegistry()
            .RegisterUpcaster<DraftV1, DraftV2>(v1 => new DraftV2(v1.Text, "first"));

        var toAnotherTarget = () => registry.RegisterUpcaster<DraftV1, DraftV3>(v1 => new DraftV3(v1.Text, "other", 1));

        ShouldRefuseSecondUpcaster(toAnotherTarget, typeof(DraftV1), typeof(DraftV2));
    }

    // ─── Precedence ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void R14_a_context_with_a_refused_setting_and_a_serialization_only_root_gets_the_setting_error()
    {
        var registry = new EventKindRegistry().Register<ShadePicked>("shade.picked.v1");

        ShouldRefuseEnumNames(() => registry.Freeze(EnumNamesBesideWriteOnlyRoot.Default), EnumNamesBesideWriteOnlyRoot.Default);
    }

    // ─── Contexts that reach the serializer by other roads ──────────────────────────────────────────

    [Fact]
    public void R15_a_converter_in_the_options_a_context_is_built_with_is_refused_by_name_or_writes_the_reflective_bytes()
    {
        var registry = new EventKindRegistry().Register<SignalSent>("signal.sent.v1");
        var context = new SignalContext(new JsonSerializerOptions { Converters = { new JsonStringEnumConverter<Signal>() } });

        ShouldRefuseOrWriteTheReflectiveBytes(registry, context, new SignalSent(Signal.On), nameof(JsonSerializerOptions.Converters));
    }

    [Fact]
    public void R16_Freeze_with_options_whose_resolver_is_a_serialization_only_context_is_refused()
    {
        var registry = new EventKindRegistry().Register<ModeProbe>("mode.probe.v1");

        ShouldRefuseWriteOnly(
            () => registry.Freeze(WriteOnlyContextMode.Default.Options), WriteOnlyContextMode.Default, parameterName: "options");
    }

    [Fact]
    public void R17_an_EventSerializer_with_options_whose_resolver_is_a_serialization_only_context_is_refused()
    {
        var registry = new EventKindRegistry().Register<ModeProbe>("mode.probe.v1");

        ShouldRefuseWriteOnly(
            () => new EventSerializer(registry, WriteOnlyContextMode.Default.Options), WriteOnlyContextMode.Default, parameterName: "options");
    }

    [Fact]
    public void R18_a_subclass_with_empty_options_over_a_serialization_only_context_is_refused()
    {
        var registry = new EventKindRegistry().Register<ModeProbe>("mode.probe.v1");
        var context = new WriteOnlyBaseBehindEmptyOptions();

        ShouldRefuseWriteOnly(() => registry.Freeze(context), context);
    }

    [Fact]
    public void R19_a_subclass_with_empty_options_over_a_string_enum_context_is_refused()
    {
        var registry = new EventKindRegistry().Register<ShadePicked>("shade.picked.v1");
        var context = new EnumNamesBaseBehindEmptyOptions();

        ShouldRefuseEnumNames(() => registry.Freeze(context), context);
    }

    // ─── Every option the context carries ───────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(ByteChangingOptions))]
    public void R20_a_context_whose_options_change_the_bytes_is_refused_by_name_or_writes_the_reflective_bytes(string row)
    {
        var (registry, context, sample, settings) = ByteChangingContext(row);

        ShouldRefuseOrWriteTheReflectiveBytes(registry, context, sample, settings);
    }

    [Fact]
    public void R21_every_public_JsonSerializerOptions_property_is_either_compared_or_exempt()
    {
        var compared = OptionNames("ComparedOptions");
        var exempt = OptionNames("ExemptOptions");
        var properties = typeof(JsonSerializerOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(property => property.Name)
            .ToArray();

        properties.Except(compared).Except(exempt).Should().BeEmpty("each JsonSerializerOptions property is compared or exempt");
        compared.Intersect(exempt).Should().BeEmpty("no property is both compared and exempt");
        compared.Concat(exempt).Except(properties).Should().BeEmpty("each listed name is a JsonSerializerOptions property");
    }

    [Fact]
    public void R22_Freeze_with_a_combined_resolver_added_to_the_chain_that_holds_a_serialization_only_context_is_refused()
    {
        var registry = new EventKindRegistry().Register<ModeProbe>("mode.probe.v1");
        var options = new JsonSerializerOptions(JsonSerializerDefaults.General);
        options.TypeInfoResolverChain.Add(JsonTypeInfoResolver.Combine(WriteOnlyContextMode.Default, DefaultMode.Default));

        ShouldRefuseWriteOnly(() => registry.Freeze(options), WriteOnlyContextMode.Default, parameterName: "options");
    }

    [Fact]
    public void R23_a_serialization_only_resolver_set_after_Freeze_with_options_never_leaves_events_unreadable()
    {
        const string kind = "mode.probe.v1";
        var options = new JsonSerializerOptions(JsonSerializerDefaults.General) { TypeInfoResolver = DefaultMode.Default };
        var serializer = new EventKindRegistry().Register<ModeProbe>(kind).Freeze(options);

        ShouldRefuseTheLateResolverOrStillRead(serializer, options, kind);
    }

    [Fact]
    public void R24_a_serialization_only_resolver_set_after_building_an_EventSerializer_never_leaves_events_unreadable()
    {
        const string kind = "mode.probe.v1";
        var options = new JsonSerializerOptions(JsonSerializerDefaults.General) { TypeInfoResolver = DefaultMode.Default };
        var serializer = new EventSerializer(new EventKindRegistry().Register<ModeProbe>(kind), options);

        ShouldRefuseTheLateResolverOrStillRead(serializer, options, kind);
    }

    // ─── Shared assertions ──────────────────────────────────────────────────────────────────────────

    private static ByteChangingRow ByteChangingContext(string row) => row switch
    {
        nameof(JsonSerializerOptions.DictionaryKeyPolicy) => new(
            new EventKindRegistry().Register<TagsFiled>("tags.filed.v1"),
            CamelCaseKeysContext.Default,
            new TagsFiled(new TagBag(new Dictionary<string, int> { ["URL"] = 4, ["url"] = 9 })),
            [nameof(JsonSerializerOptions.DictionaryKeyPolicy)]),
        nameof(JsonSerializerOptions.NumberHandling) => new(
            new EventKindRegistry().Register<CountTaken>("count.taken.v1"),
            NumbersAsStringsContext.Default,
            new CountTaken(42),
            [nameof(JsonSerializerOptions.NumberHandling)]),
        // Web defaults change three settings; a refusal may name any of them.
        nameof(JsonSerializerDefaults.Web) => new(
            new EventKindRegistry().Register<ReadingTaken>("reading.taken.v1"),
            new MetadataChildContext(new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            new ReadingTaken(new Reading(5)),
            [
                nameof(JsonSerializerOptions.PropertyNamingPolicy),
                nameof(JsonSerializerOptions.PropertyNameCaseInsensitive),
                nameof(JsonSerializerOptions.NumberHandling),
            ]),
        nameof(JsonSerializerOptions.ReferenceHandler) => new(
            new EventKindRegistry().Register<ReadingTaken>("reading.taken.v1"),
            new MetadataChildContext(new JsonSerializerOptions { ReferenceHandler = ReferenceHandler.Preserve }),
            new ReadingTaken(new Reading(5)),
            [nameof(JsonSerializerOptions.ReferenceHandler)]),
        _ => throw new ArgumentOutOfRangeException(nameof(row), row, "R20 has no such row."),
    };

    // SourceGenContextCheck's internal lists of JsonSerializerOptions property names, read by member name so that this
    // class compiles whether or not the member exists.
    private static string[] OptionNames(string memberName)
    {
        var member = typeof(SourceGenContextCheck)
            .GetMember(memberName, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .SingleOrDefault();
        var names = member switch
        {
            FieldInfo field => field.GetValue(null),
            PropertyInfo property => property.GetValue(null),
            _ => null,
        };

        return names.Should().BeAssignableTo<IEnumerable<string>>(
            "SourceGenContextCheck.{0} lists JsonSerializerOptions property names", memberName).Subject.ToArray();
    }

    // A late resolver change either throws, as read-only options do, or leaves the serializer reading what it writes.
    private static void ShouldRefuseTheLateResolverOrStillRead(IEventSerializer serializer, JsonSerializerOptions options, string kind)
    {
        var lateChange = Record.Exception(() => options.TypeInfoResolver = WriteOnlyContextMode.Default);
        if (lateChange is not null)
        {
            lateChange.Should().BeOfType<InvalidOperationException>();
            return;
        }

        var probe = new ModeProbe("set late", 3);
        var payload = serializer.SerializePayload(probe);
        var readBack = () => serializer.DeserializePayload(kind, payload);

        readBack.Should().NotThrow().Which.Should().Be(probe);
    }

    private static JsonSerializerContext ModeContext(string contextName) =>
        ModeContexts.Single(context => context.GetType().Name == contextName);

    private static void ShouldRefuseEnumNames(Func<IEventSerializer> freeze, JsonSerializerContext refusedContext) =>
        freeze.Should().ThrowExactly<ArgumentException>()
            .WithParameterName("context")
            .Which.Message.Should()
            .Contain(nameof(JsonSourceGenerationOptionsAttribute.UseStringEnumConverter))
            .And.Contain(refusedContext.GetType().Name)
            .And.Contain($"{nameof(JsonStringEnumConverter<>)}<", "the message gives the per-enum converter as the road");

    private static void ShouldRefuseWriteOnly(
        Func<IEventSerializer> freeze, JsonSerializerContext refusedContext, string parameterName = "context") =>
        freeze.Should().ThrowExactly<ArgumentException>()
            .WithParameterName(parameterName)
            .Which.Message.Should()
            .Contain(nameof(JsonSourceGenerationMode.Serialization))
            .And.Contain(refusedContext.GetType().Name)
            .And.Contain("another context", "the message says where serialization-only types go");

    // An accepted context writes the bytes Freeze() writes; a refused one names one of the settings given.
    private static void ShouldRefuseOrWriteTheReflectiveBytes(
        EventKindRegistry registry, JsonSerializerContext candidate, IEvent sample, params string[] settings)
    {
        var freeze = () => registry.Freeze(candidate);
        var refusal = Record.Exception(freeze);

        if (refusal is not null)
        {
            refusal.Should().BeOfType<ArgumentException>().Which.ParamName.Should().Be("context");
            refusal.Message.Should()
                .ContainAny(settings)
                .And.Contain(candidate.GetType().Name);
            return;
        }

        freeze().SerializePayload(sample).Should().Be(
            registry.Freeze().SerializePayload(sample), "an accepted context writes the bytes Freeze() writes");
    }

    private static void ShouldRefuseSecondUpcaster(Func<EventKindRegistry> register, Type source, Type registeredTarget) =>
        register.Should().ThrowExactly<ArgumentException>()
            .WithParameterName("upcaster")
            .Which.Message.Should()
            .Contain("already registered")
            .And.Contain(source.ToString())
            .And.Contain(registeredTarget.ToString());
}
