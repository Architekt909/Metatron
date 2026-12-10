using Metatron.Serialization;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Metatron.Trace;

namespace Metatron.Tests.Scenarios;

/// <summary>
/// Opacity, forward-compatibility, and bad-data misuse (ADR-0001 / ADR-0002).
/// Pins the ACTUAL behavior when a consumer feeds non-JSON or "invalid-looking" opaque content, constructs
/// records directly with odd fields, or drives an unregistered kind. The throughline: Metatron treats consumer
/// content as OPAQUE and forward-compatible (it neither validates it nor reshapes an unknown kind), and the
/// rare maintenance edges behave as documented. Synthetic domain only (ADR-0001).
/// </summary>
public sealed class OpacityAndForwardCompatMisuseTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    // ── Payload opacity: Metatron never parses it, so "invalid" content is fine ──────────────────────────

    [Fact]
    public void A_payload_that_is_not_valid_json_is_stored_and_returned_verbatim_and_does_not_break_the_chain()
    {
        // The payload is OPAQUE (ADR-0001) — Metatron never parses it. "not json at all{[" must round-trip
        // byte-identical through the encrypted+keyed store and leave the tamper-evident chain valid.
        using var temp = new TempEventStore(
            new ManualClock(Origin), new MonotonicIdGenerator(),
            password: "pw", chainKeyProvider: new InMemoryKeyProvider());

        const string notJson = "not json at all{[ \0 ";
        temp.Store.Append(new EventData { StreamId = "s", Kind = "k", Payload = notJson, SchemaVersion = 1 });

        temp.Store.ReadStream("s").Single().Payload.Should().Be(notJson);
        temp.Store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    public void A_whitespace_only_kind_is_accepted_because_only_null_or_empty_is_rejected()
    {
        // The registry rejects only a null or empty kind (a kind is a lookup key), so a whitespace kind registers.
        // The writer is stricter: EventData.ValidateForAppend refuses a whitespace kind, so an event registered
        // under one can be read by kind but never appended. This pins the registry's side of that mismatch, so a
        // change to either boundary is a visible decision rather than an accident.
        var registry = new EventKindRegistry();
        var register = () => registry.Register<SampleEvent>("   ");

        register.Should().NotThrow();
        registry.TryGetType("   ", out var type).Should().BeTrue();
        type.Should().Be<SampleEvent>();
    }

    // ── Records constructed directly with odd fields stay opaque bookkeeping ─────────────────────────────

    [Fact]
    public void An_envelope_constructed_directly_with_a_negative_sequence_round_trips_through_the_ndjson_trace()
    {
        // EventEnvelope fields are foundation bookkeeping the store normally assigns; a consumer CAN construct
        // one directly (e.g. to write a trace line) with any value. Metatron does not validate Sequence — the
        // trace is a faithful, lossless mirror, so a negative sequence survives the round-trip verbatim.
        var hand = new EventEnvelope
        {
            Id = "x",
            Sequence = -42,
            OccurredAt = Origin,
            StreamId = "s",
            Kind = "k",
            Payload = "{}",
            SchemaVersion = -1,
        };

        var back = NdjsonEventFormat.FromLine(NdjsonEventFormat.ToLine(hand));

        back.Should().Be(hand, "the NDJSON trace round-trips every envelope field verbatim, validating none");
        back.Sequence.Should().Be(-42);
    }

    // ── Unknown kind forward-compat: RawUnknownEvent preserves JSON and re-serializes losslessly ─────────

    [Fact]
    public void An_unknown_kind_round_trips_losslessly_and_the_preserved_json_re_serializes_byte_identically()
    {
        var registry = new EventKindRegistry().Register<SampleEvent>("known.v1");
        var ser = new EventSerializer(registry);

        // A payload from a producer the consumer has never registered, with nested structure + unicode.
        const string foreignJson = """{"futureField":[1,2,3],"name":"naïve ☃","nested":{"x":true}}""";
        var decoded = ser.DeserializePayload("totally.unknown.v9", foreignJson);

        decoded.Should().BeOfType<RawUnknownEvent>();
        var raw = (RawUnknownEvent)decoded;
        raw.Kind.Should().Be("totally.unknown.v9");
        raw.RawJson.Should().Be(foreignJson, "the original JSON is preserved verbatim — never reshaped or dropped");

        // Writing the held event back through the same serializer (a log copy, a read-modify-rewrite) emits the
        // original kind and the original bytes, not a reflective {"Kind","RawJson"} wrapper: a forward-compatible
        // consumer can read, hold and re-emit an unknown event without data loss.
        ser.KindOf(raw).Should().Be("totally.unknown.v9");
        ser.SerializePayload(raw).Should().Be(foreignJson);
    }

    // ── Maintenance & rebuild edges ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void Rewriting_a_nonexistent_sequence_throws_naming_the_sequence_and_changes_nothing()
    {
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        temp.Store.Append(new EventData { StreamId = "s", Kind = "k", Payload = "{}", SchemaVersion = 1 });

        var rewrite = () => temp.Store.Maintenance.RewritePayload(999, "{}");

        rewrite.Should().Throw<InvalidOperationException>().WithMessage("*no event at sequence 999*");
        temp.Store.VerifyIntegrity().IsValid.Should().BeTrue("a failed rewrite leaves the chain untouched");
    }

    [Fact]
    public void Archiving_an_inverted_range_writes_an_empty_archive_rather_than_throwing()
    {
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        temp.Store.Append(new EventData { StreamId = "s", Kind = "k", Payload = "{}", SchemaVersion = 1 });

        // from > to is an EMPTY range, a benign no-op: the export writes a zero-event archive (documented
        // graceful handling — an empty segment is valid history, not an error).
        var result = temp.Store.Maintenance.ArchiveSegment(fromSequence: 5, toSequence: 2);

        result.EventCount.Should().Be(0);
        SegmentArchive.Read(result.Path).Should().BeEmpty();
    }

    [Fact]
    public void Truncating_the_whole_log_with_a_covering_watermark_empties_it_and_still_verifies()
    {
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        for (var i = 0; i < 3; i++)
            temp.Store.Append(new EventData { StreamId = "s", Kind = "k", Payload = "{}", SchemaVersion = 1 });

        // keepFrom = head + 1 removes everything; coveredThrough = head proves the whole prefix is covered.
        var removed = temp.Store.Maintenance.TruncateBelow(keepFromSequence: 4, coveredThroughSequence: 3);

        removed.Should().Be(3);
        temp.Store.ReadFrom(0).Should().BeEmpty();
        temp.Store.LastSequence.Should().Be(0);
        temp.Store.VerifyIntegrity().IsValid.Should().BeTrue("the emptied log re-anchors to the empty head");
    }
}
