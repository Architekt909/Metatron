using System.Text.Json;
using CsCheck;
using Metatron.Serialization;
using Metatron.Testing;

namespace Metatron.Tests;

/// <summary>
/// Upcasting / event revisions (Metatron ADR-0010): retired kinds keep deserializing into their
/// historical shapes and are chained (oldest → … → current) to the current shape on read; non-evolving
/// kinds and unknown kinds behave exactly as before; the registry rejects broken chains at registration;
/// and the Metatron.Testing fixture helper is the committed-corpus regression net.
/// </summary>
public sealed class UpcastingTests
{
    private sealed record NoteAddedV1(string Text) : IEvent;

    private sealed record NoteAddedV2(string Text, string Author) : IEvent;

    private sealed record NoteAddedV3(string Text, string Author, int Priority) : IEvent;

    private sealed record UnrelatedEvent(int N) : IEvent;

    // The evolved-kind scenario per the permanent rule: each shape revision got a NEW suffixed kind; the
    // old kind strings stay forever and keep reading (ADR-0001), upcasting to the current shape (ADR-0010).
    private static EventSerializer NewSerializer() => new(NewRegistry());

    private static EventKindRegistry NewRegistry() => new EventKindRegistry()
        .RegisterCurrent<NoteAddedV3>("note.added.v3")
        .RegisterRevision<NoteAddedV1>("note.added.v1")
        .RegisterRevision<NoteAddedV2>("note.added.v2")
        .RegisterUpcaster<NoteAddedV1, NoteAddedV2>(v1 => new NoteAddedV2(v1.Text, "unknown"))
        .RegisterUpcaster<NoteAddedV2, NoteAddedV3>(v2 => new NoteAddedV3(v2.Text, v2.Author, 0));

    [Fact]
    public void Oldest_revision_chains_through_every_upcaster_to_the_current_shape()
    {
        var @event = NewSerializer().DeserializePayload("note.added.v1", """{"Text":"hi"}""");

        @event.Should().Be(new NoteAddedV3("hi", "unknown", 0));
    }

    [Fact]
    public void Middle_revision_enters_the_chain_at_its_own_link()
    {
        var @event = NewSerializer().DeserializePayload("note.added.v2", """{"Text":"hi","Author":"ada"}""");

        @event.Should().Be(new NoteAddedV3("hi", "ada", 0));
    }

    [Fact]
    public void The_current_kind_deserializes_directly_with_no_upcasting()
    {
        var @event = NewSerializer().DeserializePayload("note.added.v3", """{"Text":"hi","Author":"ada","Priority":2}""");

        @event.Should().Be(new NoteAddedV3("hi", "ada", 2));
    }

    [Fact]
    public void Unknown_kinds_still_round_trip_losslessly_as_raw_unknown_events()
    {
        var @event = NewSerializer().DeserializePayload("never.seen.v1", """{"x":1}""");

        @event.Should().Be(new RawUnknownEvent("never.seen.v1", """{"x":1}"""));
    }

    [Fact]
    public void A_revision_is_a_read_only_target_so_appending_one_fails_loudly()
    {
        var serializer = NewSerializer();

        // No reverse mapping for revisions: a retired kind can never be resurrected on the write path.
        var kindOf = () => serializer.KindOf(new NoteAddedV1("hi"));
        kindOf.Should().Throw<InvalidOperationException>();

        // The upcasted result, by contrast, is the current type and serializes under the current kind.
        var upcasted = serializer.DeserializePayload("note.added.v1", """{"Text":"hi"}""");
        serializer.KindOf(upcasted).Should().Be("note.added.v3");
    }

    [Fact]
    public void Kinds_with_no_revisions_are_untouched_by_unrelated_chains()
    {
        var registry = NewRegistry().Register<UnrelatedEvent>("unrelated.v1");
        var serializer = new EventSerializer(registry);

        serializer.DeserializePayload("unrelated.v1", """{"N":7}""").Should().Be(new UnrelatedEvent(7));
    }

    [Fact]
    public void The_registry_rejects_self_mappings_conflicts_and_cycles_at_registration()
    {
        var selfMap = () => new EventKindRegistry()
            .RegisterUpcaster<NoteAddedV1, NoteAddedV1>(v1 => v1);
        selfMap.Should().Throw<ArgumentException>().WithMessage("*itself*");

        var conflictingFrom = () => NewRegistry()
            .RegisterUpcaster<NoteAddedV1, NoteAddedV3>(v1 => new NoteAddedV3(v1.Text, "x", 1));
        conflictingFrom.Should().Throw<ArgumentException>().WithMessage("*already registered*");

        var cycle = () => NewRegistry()
            .RegisterUpcaster<NoteAddedV3, NoteAddedV1>(v3 => new NoteAddedV1(v3.Text));
        cycle.Should().Throw<ArgumentException>().WithMessage("*cycle*");

        var conflictingRevision = () => NewRegistry().RegisterRevision<NoteAddedV3>("note.added.v1");
        conflictingRevision.Should().Throw<ArgumentException>().WithMessage("*already registered*");
    }

    [Fact]
    public void A_null_returning_upcaster_is_a_loud_error_never_silent_loss()
    {
        var serializer = new EventSerializer(new EventKindRegistry()
            .RegisterRevision<NoteAddedV1>("note.added.v1")
            .RegisterUpcaster<NoteAddedV1, NoteAddedV2>(_ => null!));

        var deserialize = () => serializer.DeserializePayload("note.added.v1", """{"Text":"hi"}""");

        deserialize.Should().Throw<InvalidOperationException>().WithMessage("*returned null*");
    }

    [Fact]
    public void The_fixture_helper_verifies_a_committed_corpus_and_reports_every_mismatch()
    {
        var serializer = NewSerializer();

        // The healthy corpus — the regression net a consumer commits next to its golden traces.
        UpcastingFixture.AssertAll(serializer,
        [
            new UpcastExpectation { Kind = "note.added.v1", PayloadJson = """{"Text":"a"}""", Expected = new NoteAddedV3("a", "unknown", 0) },
            new UpcastExpectation { Kind = "note.added.v2", PayloadJson = """{"Text":"b","Author":"ada"}""", Expected = new NoteAddedV3("b", "ada", 0) },
            new UpcastExpectation { Kind = "note.added.v3", PayloadJson = """{"Text":"c","Author":"ada","Priority":3}""", Expected = new NoteAddedV3("c", "ada", 3) },
        ]);

        // A drifted chain: BOTH broken cases are reported in one aggregated failure, not just the first.
        var verify = () => UpcastingFixture.AssertAll(serializer,
        [
            new UpcastExpectation { Kind = "note.added.v1", PayloadJson = """{"Text":"a"}""", Expected = new NoteAddedV3("a", "WRONG", 0) },
            new UpcastExpectation { Kind = "note.added.v2", PayloadJson = """{"Text":"b","Author":"ada"}""", Expected = new NoteAddedV3("b", "ada", 9) },
            new UpcastExpectation { Kind = "note.added.v3", PayloadJson = """{"Text":"c","Author":"ada","Priority":3}""", Expected = new NoteAddedV3("c", "ada", 3) },
        ]);

        var message = verify.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Contain("2 of 3").And.Contain("note.added.v1").And.Contain("note.added.v2");
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Property_upcasting_is_deterministic_and_value_exact_for_any_payload()
    {
        // Invariant (ADR-0010): for ANY v1 payload, the chain yields exactly the expected current shape,
        // and deserializing twice yields equal results — replay through upcasters stays deterministic.
        var genText = Gen.Int['a', 'z'].Select(i => (char)i).Array[0, 20].Select(chars => new string(chars));

        genText.Sample(text =>
        {
            var serializer = NewSerializer();
            var payload = JsonSerializer.Serialize(new NoteAddedV1(text));

            var first = serializer.DeserializePayload("note.added.v1", payload);
            var second = serializer.DeserializePayload("note.added.v1", payload);

            return first.Equals(new NoteAddedV3(text, "unknown", 0)) && first.Equals(second);
        });
    }
}
