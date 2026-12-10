using System.Text.Json.Serialization;
using Metatron;
using Metatron.Serialization;

namespace Metatron.Tests;

/// <summary>
/// ADR-0055 — the first-class source-generated serializer path. <see cref="EventSerializer.SourceGenerated"/>
/// (over <see cref="EventKindRegistry.Freeze(JsonSerializerContext)"/>) wires a source-generated
/// <c>JsonSerializerContext</c> as the payload resolver (no runtime reflection) and FAILS FAST at construction
/// when the context does not cover every registered kind — turning a runtime trim/AOT failure into a clear
/// startup error. The reflective constructor remains the non-AOT fallback (covered by EventSerializerTests).
/// </summary>
public sealed partial class SourceGeneratedSerializerTests
{
    internal sealed record PinnedNoteAdded(string Text) : IEvent;
    internal sealed record PinnedNoteRemoved(string Id) : IEvent;
    internal sealed record UncoveredEvent(int N) : IEvent;

    // A source-generated context covering ONLY the two "pinned" kinds — deliberately NOT UncoveredEvent, so the
    // fail-fast coverage check has something to catch.
    [JsonSerializable(typeof(PinnedNoteAdded))]
    [JsonSerializable(typeof(PinnedNoteRemoved))]
    internal sealed partial class CoveringContext : JsonSerializerContext;

    internal sealed record Wrapper(object Inner) : IEvent;
    internal sealed record NotInTheContext(int N);

    // Covers the registered event and the declared type of its property, but not the runtime type stored in it.
    [JsonSerializable(typeof(Wrapper))]
    internal sealed partial class WrapperOnlyContext : JsonSerializerContext;

    internal sealed record TwoWordNote(string NoteText, int PageCount) : IEvent;

    // A context whose own options would rename every property (NoteText -> note_text). Freeze(context) refuses a
    // context whose options differ from the default options.
    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
    [JsonSerializable(typeof(TwoWordNote))]
    internal sealed partial class SnakeCaseContext : JsonSerializerContext;

    [Fact]
    public void Freeze_with_a_context_refuses_the_contexts_naming_policy()
    {
        // A type the context generates in Metadata mode takes the context's naming policy, so a context with one could
        // write other bytes than the reflective path or read old payloads back as default values. The contract changed
        // from "the policy is ignored" to "the context must have default options" (batch 11 ruling).
        var registry = new EventKindRegistry().Register<TwoWordNote>("note.two.words.v1");

        var freeze = () => registry.Freeze(SnakeCaseContext.Default);

        freeze.Should().ThrowExactly<ArgumentException>()
            .WithParameterName("context")
            .Which.Message.Should()
            .Contain(nameof(System.Text.Json.JsonSerializerOptions.PropertyNamingPolicy))
            .And.Contain(nameof(SnakeCaseContext));
    }

    [Fact]
    public void The_frozen_serializer_resolves_through_the_context_and_never_falls_back_to_reflection()
    {
        // A trimmed or AOT consumer has no reflection metadata, so Freeze(context) must resolve every type through the
        // context. The unit suite cannot switch reflection off, but it can see the difference: a runtime type the
        // context does not cover is refused through the context, where a reflective resolver would serialize it.
        var serializer = new EventKindRegistry().Register<Wrapper>("wrapper.v1").Freeze(WrapperOnlyContext.Default);

        var payload = new Wrapper(new NotInTheContext(1));

        // The control: the reflective path serializes the same value, so the refusal below is the resolver's doing.
        new EventKindRegistry().Register<Wrapper>("wrapper.v1").Freeze().SerializePayload(payload).Should().Contain("\"N\":1");
        var throughContext = () => serializer.SerializePayload(payload);
        throughContext.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void SourceGenerated_round_trips_a_known_kind()
    {
        var ser = EventSerializer.SourceGenerated(
            new EventKindRegistry()
                .Register<PinnedNoteAdded>("pin.note.added.v1")
                .Register<PinnedNoteRemoved>("pin.note.removed.v1"),
            CoveringContext.Default);

        var original = new PinnedNoteAdded("hello");
        ser.DeserializePayload("pin.note.added.v1", ser.SerializePayload(original)).Should().Be(original);
    }

    [Fact]
    public void SourceGenerated_resolves_through_the_context_and_never_falls_back_to_reflection()
    {
        // A round trip passes with or without the context, so it cannot show which resolver ran. A runtime type the
        // context does not cover can: the context refuses it, where a reflective resolver serializes it.
        var serializer = EventSerializer.SourceGenerated(
            new EventKindRegistry().Register<Wrapper>("wrapper.v1"), WrapperOnlyContext.Default);
        var payload = new Wrapper(new NotInTheContext(1));

        // The control: the reflective path serializes the same value, so the refusal below is the resolver's doing.
        new EventSerializer(new EventKindRegistry().Register<Wrapper>("wrapper.v1")).SerializePayload(payload).Should().Contain("\"N\":1");
        var throughContext = () => serializer.SerializePayload(payload);
        throughContext.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void SourceGenerated_fails_fast_when_the_context_misses_a_current_kind()
    {
        // UncoveredEvent is registered but absent from CoveringContext — construction must throw an actionable
        // error naming the kind and type (and how to fix it), not defer to a runtime NotSupportedException.
        var act = () => EventSerializer.SourceGenerated(
            new EventKindRegistry()
                .Register<PinnedNoteAdded>("pin.note.added.v1")
                .Register<UncoveredEvent>("pin.uncovered.v1"),
            CoveringContext.Default);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*pin.uncovered.v1*")
            .WithMessage("*UncoveredEvent*")
            .WithMessage("*JsonSerializable*");
    }

    [Fact]
    public void SourceGenerated_also_requires_coverage_for_historical_revision_kinds()
    {
        // Revisions are read targets too (ADR-0010): a retired kind whose type the context misses would fail
        // only when that old kind is read in a trimmed binary. The coverage check runs over revisions as well
        // (and fires before the upcaster-chain validation), so the throw names the uncovered revision kind.
        var act = () => EventSerializer.SourceGenerated(
            new EventKindRegistry()
                .RegisterCurrent<PinnedNoteAdded>("pin.note.added.v1")
                .RegisterRevision<UncoveredEvent>("pin.note.added.v0"),
            CoveringContext.Default);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*pin.note.added.v0*")
            .WithMessage("*UncoveredEvent*");
    }

    [Fact]
    public void SourceGenerated_rejects_a_null_registry_or_context()
    {
        var registry = new EventKindRegistry().Register<PinnedNoteAdded>("pin.note.added.v1");

        var nullRegistry = () => EventSerializer.SourceGenerated(null!, CoveringContext.Default);
        nullRegistry.Should().Throw<ArgumentNullException>();

        var nullContext = () => EventSerializer.SourceGenerated(registry, null!);
        nullContext.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void SourceGenerated_returns_a_frozen_snapshot_unaffected_by_later_registration()
    {
        // It returns the FROZEN serializer (ADR-0034): the snapshot is immutable, so a kind registered AFTER the
        // freeze is not visible to it — it reads that kind as an unknown, exactly like registry.Freeze().
        var registry = new EventKindRegistry().Register<PinnedNoteAdded>("pin.note.added.v1");
        var ser = EventSerializer.SourceGenerated(registry, CoveringContext.Default);

        registry.Register<PinnedNoteRemoved>("pin.note.removed.v1");

        ser.DeserializePayload("pin.note.removed.v1", """{"Id":"x"}""")
            .Should().BeOfType<RawUnknownEvent>("the frozen snapshot predates the later registration");
    }
}
