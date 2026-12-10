using System.Text.Json;
using CsCheck;
using Metatron.Security;
using Metatron.Serialization;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Serialization contract (ADR-0002): registry-based polymorphism by stable kind, with unknown kinds
/// preserved as <see cref="RawUnknownEvent"/>.
/// </summary>
public sealed class EventSerializerTests
{
    private static EventSerializer NewSerializer() =>
        new(new EventKindRegistry()
            .Register<SampleEvent>("sample.v1")
            .Register<OtherEvent>("other.v1"));

    [Fact]
    public void KindOf_returns_the_registered_kind()
    {
        NewSerializer().KindOf(new SampleEvent(1, "a")).Should().Be("sample.v1");
    }

    [Fact]
    public void KindOf_throws_for_an_unregistered_type()
    {
        var ser = new EventSerializer(new EventKindRegistry());
        var act = () => ser.KindOf(new SampleEvent(1, "a"));
        act.Should().Throw<InvalidOperationException>().WithMessage("*SampleEvent*"); // names the offending type
    }

    [Fact]
    public void Known_kind_round_trips_to_an_equal_value()
    {
        var ser = NewSerializer();
        var original = new SampleEvent(42, "hello");
        var payload = ser.SerializePayload(original);
        ser.DeserializePayload("sample.v1", payload).Should().Be(original);
    }

    [Fact]
    public void Unknown_kind_deserializes_to_RawUnknownEvent_preserving_json()
    {
        var ser = NewSerializer();
        const string payload = """{"value":7,"note":"x"}""";
        ser.DeserializePayload("not.registered.v9", payload)
            .Should().Be(new RawUnknownEvent("not.registered.v9", payload));
    }

    [Fact]
    public void Unknown_kind_round_trips_WRITE_lossless_through_RawUnknownEvent()
    {
        // ADR-0001/0002: an unknown kind must round-trip LOSSLESSLY both ways. Reading yields a RawUnknownEvent
        // preserving the original JSON; writing it back (a log copy / read-modify-rewrite passes unknown events
        // back through the serializer) must reproduce the SAME kind and the SAME bytes — not throw on the
        // fallback type (KindOf), and not emit a reflective {"Kind","RawJson"} wrapper (SerializePayload).
        // Read-lossless but NOT write-lossless is not good enough. Both serializers.
        const string kind = "not.registered.v9";
        const string payload = """{"value":7,"note":"x"}""";
        var registry = new EventKindRegistry().Register<SampleEvent>("sample.v1");

        foreach (var ser in new IEventSerializer[] { new EventSerializer(registry), registry.Freeze() })
        {
            var read = ser.DeserializePayload(kind, payload);
            read.Should().BeOfType<RawUnknownEvent>();
            ser.KindOf(read).Should().Be(kind);
            ser.SerializePayload(read).Should().Be(payload);
        }
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Property_known_events_round_trip_for_arbitrary_values()
    {
        var ser = NewSerializer();
        var gen =
            from v in Gen.Int
            from s in Gen.String
            select new SampleEvent(v, s);

        gen.Sample(original =>
            ser.DeserializePayload("sample.v1", ser.SerializePayload(original)).Equals(original));
    }

    [Fact]
    public void Constructor_rejects_a_null_registry()
    {
        var act = () => new EventSerializer(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Custom_serializer_options_are_honored_not_ignored()
    {
        var ser = new EventSerializer(
            new EventKindRegistry().Register<SampleEvent>("sample.v1"),
            new JsonSerializerOptions(JsonSerializerDefaults.General) { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        var payload = ser.SerializePayload(new SampleEvent(42, "hello"));

        // CamelCase property names only appear if the PASSED options were used (not a default-constructed set).
        payload.Should().Contain("\"value\"").And.NotContain("\"Value\"");
    }

    [Fact]
    public void KindOf_rejects_a_null_event()
    {
        var act = () => NewSerializer().KindOf(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void SerializePayload_rejects_a_null_event()
    {
        var act = () => NewSerializer().SerializePayload(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void DeserializePayload_rejects_a_null_or_empty_kind(string? kind)
    {
        var act = () => NewSerializer().DeserializePayload(kind!, "{}");
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void DeserializePayload_rejects_a_null_payload()
    {
        // An UNREGISTERED kind pins the guard: with the null-check removed, a registered kind would still
        // throw inside the JSON deserializer, but an unregistered kind would return RawUnknownEvent(null)
        // instead of throwing — so only the unregistered path actually proves the guard fires.
        var act = () => NewSerializer().DeserializePayload("never.registered.kind.v1", null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Deserializing_a_shredded_payload_yields_the_shredded_marker_and_never_throws()
    {
        // A crypto-shredded event (ADR-0018) reads its payload back as the defined marker
        // {"metatron.shredded":true}. A consumer then routes that marker through the typed serializer by its
        // (still-readable) kind. The marker carries NONE of the event's own fields, so deserializing it into a
        // type with a `required` member would make System.Text.Json throw a JsonException, turning "this stream was
        // forgotten" into a hard read crash. The serializer returns the marker instead, preserved.
        var ser = new EventSerializer(new EventKindRegistry().Register<RequiredFieldEvent>("ledger.entry.v1"));

        IEvent result = null!;
        var act = () => result = ser.DeserializePayload("ledger.entry.v1", ShreddedPayload.Json);

        act.Should().NotThrow("a shredded payload is a defined outcome, not a deserialization failure");
        result.Should().BeOfType<RawUnknownEvent>()
            .Which.Should().BeEquivalentTo(new RawUnknownEvent("ledger.entry.v1", ShreddedPayload.Json),
                "the shredded marker is preserved verbatim under the event's kind, exactly like an opaque unknown payload");
        ShreddedPayload.IsShredded(((RawUnknownEvent)result).RawJson).Should().BeTrue();
    }

    [Fact]
    public void A_shredded_payload_for_a_kind_with_no_required_members_also_yields_the_marker_not_a_blank_event()
    {
        // The guard fires on the payload being the shredded marker, BEFORE the typed deserialize — independent
        // of whether the target type happens to tolerate missing fields. Otherwise a shredded SampleEvent would
        // silently deserialize to SampleEvent(0, null), masquerading as a real (zeroed) event rather than the
        // honest "forgotten" marker.
        var ser = NewSerializer();

        ser.DeserializePayload("sample.v1", ShreddedPayload.Json)
            .Should().Be(new RawUnknownEvent("sample.v1", ShreddedPayload.Json));
    }

    [Fact]
    public void Known_event_round_trips_unicode_and_control_characters()
    {
        var ser = NewSerializer();
        // Unicode, a surrogate pair, a tab, a newline, a quote and a control char must all survive the
        // JSON round-trip exactly — the payload is opaque text, never reinterpreted.
        var original = new SampleEvent(7, "héllo\t\U0001F511\n\"q\" \u0001 \U0001D11E end");
        ser.DeserializePayload("sample.v1", ser.SerializePayload(original)).Should().Be(original);
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Property_unknown_kind_preserves_any_payload_string_verbatim()
    {
        var ser = NewSerializer();
        // An unregistered kind is opaque pass-through: the EXACT input is preserved as RawUnknownEvent,
        // whatever it is (even non-JSON) — never parsed, never lost (forward-compatibility, ADR-0002).
        Gen.String.Sample(payload =>
            ser.DeserializePayload("never.registered.v1", payload)
                is RawUnknownEvent { Kind: "never.registered.v1" } raw && raw.RawJson == payload);
    }
}
