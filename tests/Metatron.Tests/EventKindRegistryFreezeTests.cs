using System.Text.Json;
using System.Text.Json.Serialization;
using Metatron.Serialization;

namespace Metatron.Tests;

/// <summary>
/// What <see cref="EventKindRegistry.Freeze(JsonSerializerOptions)"/> / <see cref="EventKindRegistry.Freeze(JsonSerializerContext)"/>
/// hand back (Metatron ADR-0010 / ADR-0034 / ADR-0055): a serializer that exists only for a validated registry, uses
/// the JSON options the consumer passed, refuses a source-generated context that misses a kind (naming the context,
/// the kind and the fix), and is a snapshot that later registrations on the source registry cannot change.
/// </summary>
public sealed partial class EventKindRegistryFreezeTests
{
    internal sealed record NoteTaken(string NoteText) : IEvent;
    internal sealed record Unrelated(int N) : IEvent;
    internal sealed record Alpha(int N) : IEvent;
    internal sealed record Beta(int N) : IEvent;
    internal sealed record V1(string Text) : IEvent;
    internal sealed record V2(string Text) : IEvent;
    internal sealed record V3(string Text) : IEvent;

    // Covers an unrelated type only, so a registry holding NoteTaken is NOT covered by it.
    [JsonSerializable(typeof(Unrelated))]
    internal sealed partial class UnrelatedOnlyContext : JsonSerializerContext;

    [Fact]
    public void Freeze_serializes_with_the_json_options_the_consumer_passed()
    {
        var serializer = new EventKindRegistry()
            .Register<NoteTaken>("note.taken.v1")
            .Freeze(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });

        serializer.SerializePayload(new NoteTaken("hi")).Should().Be("""{"note_text":"hi"}""");
    }

    [Fact]
    public void Freeze_with_a_context_missing_a_kind_names_the_context_the_kind_and_the_fix()
    {
        var act = () => new EventKindRegistry()
            .Register<NoteTaken>("note.taken.v1")
            .Freeze(UnrelatedOnlyContext.Default);

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Be(
            "The source-generated JsonSerializerContext 'UnrelatedOnlyContext' has no metadata for kind 'note.taken.v1' " +
            $"(type {typeof(NoteTaken)}), so a trimmed or NativeAOT consumer would fail at runtime when it reads that kind. " +
            "Add [JsonSerializable(typeof(NoteTaken))] to the context and regenerate. It must cover EVERY registered " +
            "kind, current shapes AND revision types (Metatron ADR-0055 / ADR-0010).");
    }

    // ─── Freeze: the mandatory-validation, immutable build step (ADR-0034) ────────────────────────────

    [Fact]
    public void Freeze_rejects_a_missing_middle_upcaster_naming_the_dead_end()
    {
        // ADR-0034 regression: the build step must make the opt-in Validate mandatory. V3 is current, V1->V2 is
        // wired, V2->V3 is forgotten — without Freeze, ApplyUpcasters would silently return a V2-shaped event.
        // Freeze must refuse to hand back a serializer at all, naming V2 as the dead-end.
        var registry = new EventKindRegistry()
            .RegisterCurrent<V3>("evt.v3")
            .RegisterRevision<V1>("evt.v1")
            .RegisterUpcaster<V1, V2>(v => new V2(v.Text));
        // (V2->V3 deliberately NOT registered.)

        Action freeze = () => registry.Freeze();

        freeze.Should().Throw<InvalidOperationException>()
            .WithMessage("*unreachable*")
            .And.Message.Should().Contain("V2");
    }

    [Fact]
    public void Freeze_returns_a_validated_serializer_that_upcasts_a_complete_chain_to_the_current_shape()
    {
        var serializer = new EventKindRegistry()
            .RegisterCurrent<V3>("evt.v3")
            .RegisterRevision<V1>("evt.v1")
            .RegisterRevision<V2>("evt.v2")
            .RegisterUpcaster<V1, V2>(v => new V2(v.Text + "+2"))
            .RegisterUpcaster<V2, V3>(v => new V3(v.Text + "+3"))
            .Freeze();

        // A retired-kind read chains all the way to the current shape, exactly like EventSerializer.
        serializer.DeserializePayload("evt.v1", """{"Text":"x"}""").Should().Be(new V3("x+2+3"));
        // An unknown kind still falls back losslessly; the current kind round-trips.
        serializer.DeserializePayload("never.v9", """{"a":1}""").Should().Be(new RawUnknownEvent("never.v9", """{"a":1}"""));
        serializer.KindOf(new V3("z")).Should().Be("evt.v3");
    }

    [Fact]
    public void A_frozen_serializer_is_a_snapshot_unaffected_by_later_registration_on_the_source_registry()
    {
        // The immutability guarantee: Freeze snapshots the maps, so registering a NEW kind on the source
        // registry afterward cannot change how the already-frozen serializer reads. A plain EventSerializer
        // (which reads the registry live) would see the late registration; the frozen one must not.
        var registry = new EventKindRegistry().Register<Alpha>("alpha.v1");
        var frozen = registry.Freeze();

        registry.Register<Beta>("beta.v1"); // mutate the source AFTER freezing

        // The frozen serializer never learned about Beta's kind — it still treats it as unknown.
        frozen.DeserializePayload("beta.v1", """{"N":5}""").Should().Be(new RawUnknownEvent("beta.v1", """{"N":5}"""));
        // Sanity: a live serializer over the same (now-mutated) registry DOES see Beta — proving the snapshot
        // is what isolates the frozen one, not a quirk of the test data.
        new EventSerializer(registry).DeserializePayload("beta.v1", """{"N":5}""").Should().Be(new Beta(5));
    }
}
