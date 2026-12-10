using CsCheck;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Metatron.Tests.Golden;
using Metatron.Trace;

namespace Metatron.Tests;

/// <summary>
/// The replay oracle (ADR-0002 #4), riding the PUBLIC API since ADR-0019 — Metatron is its own first
/// consumer: the committed golden NDJSON record pins replay behavior via <see cref="ReplayOracle"/>, and
/// — fuzzed — the NDJSON trace round-trips every envelope losslessly. Re-baseline the golden ONLY via
/// <c>scripts/replay-baseline.*</c> (sets <c>METATRON_REBASELINE=1</c>).
/// </summary>
public sealed class ReplayOracleTests
{
    private const string GoldenName = "event-log.ndjson";

    private static readonly DateTimeOffset PropOrigin = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    // UTC offsets run from -14:00 to +14:00, in whole minutes (the range and granularity DateTimeOffset accepts).
    private const int MaxOffsetMinutes = 14 * 60;

    // Text that can break a JSON line format: every ASCII character (control characters, the quote and the
    // backslash included), any other BMP character, and supplementary-plane characters as valid surrogate pairs.
    // Lone surrogates are left out: they are not valid UTF-16 text, so no UTF-8 line format can carry them.
    private static readonly Gen<string> AnyText =
        Gen.Frequency(
                (4, Gen.Int[0, 0x7F].Select(c => ((char)c).ToString())),
                (2, Gen.OneOf(Gen.Int[0x80, 0xD7FF], Gen.Int[0xE000, 0xFFFF]).Select(c => ((char)c).ToString())),
                (1, Gen.Int[0x10000, 0x10FFFF].Select(char.ConvertFromUtf32)))
            .Array[0, 12].Select(string.Concat);

    private static readonly Gen<EventEnvelope> GenEvent =
        from id in AnyText
        from seq in Gen.Long[0, 1_000_000]
        from secs in Gen.Int[0, 100_000]
        from offsetMinutes in Gen.Int[-MaxOffsetMinutes, MaxOffsetMinutes]
        from stream in AnyText
        from kind in AnyText
        from payload in AnyText
        from schemaVersion in Gen.Int[0, 10]
        from correlationId in AnyText.Null(0.25)
        from causationId in AnyText.Null(0.25)
        from metadata in AnyText.Null(0.25)
        select new EventEnvelope
        {
            Id = id,
            Sequence = seq,
            OccurredAt = new DateTimeOffset(PropOrigin.DateTime.AddSeconds(secs), TimeSpan.FromMinutes(offsetMinutes)),
            StreamId = stream,
            Kind = kind,
            Payload = payload,
            SchemaVersion = schemaVersion,
            CorrelationId = correlationId,
            CausationId = causationId,
            Metadata = metadata,
        };

    [Fact]
    public void Golden_record_replays_to_the_expected_projection_state()
    {
        // The whole ADR-0019 consumer workflow in two calls: pin the trace, fold it, assert the state.
        var events = ReplayOracle.VerifyTrace(GoldenName, OracleScenario.Events);
        var projection = ReplayOracle.Fold(events, () => new SummingProjection());

        projection.Sum.Should().Be(OracleScenario.ExpectedSum);
        projection.Position.Should().Be(events.Count);
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Property_ndjson_round_trips_every_envelope_field()
    {
        // Record equality compares OccurredAt as an instant, so the offset is compared on its own: a trace that
        // normalized every timestamp to UTC would keep the instant and lose the offset the producer recorded.
        GenEvent.List[0, 20].Sample(events =>
        {
            var read = ReplayOracle.FromTrace(ReplayOracle.ToTrace(events));
            return read.SequenceEqual(events)
                && read.Select(e => e.OccurredAt.Offset).SequenceEqual(events.Select(e => e.OccurredAt.Offset));
        });
    }
}
