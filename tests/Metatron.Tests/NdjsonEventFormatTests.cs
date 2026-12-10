using System.Text.Json;
using Metatron.Trace;

namespace Metatron.Tests;

/// <summary>NDJSON trace format (ADR-0002 #1): compact, one-event-per-line, lossless round-trip.</summary>
public sealed class NdjsonEventFormatTests
{
    private static EventEnvelope Env(long seq, string payload) => new()
    {
        Id = $"evt-{seq}",
        Sequence = seq,
        OccurredAt = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero),
        StreamId = "s",
        Kind = "k.v1",
        Payload = payload,
        SchemaVersion = 1,
    };

    [Fact]
    public void ToLine_then_FromLine_round_trips_one_event()
    {
        var original = Env(1, """{"n":5}""");
        NdjsonEventFormat.FromLine(NdjsonEventFormat.ToLine(original)).Should().Be(original);
    }

    [Fact]
    public void WriteAll_then_ReadAll_round_trips_a_sequence()
    {
        EventEnvelope[] events = [Env(1, """{"n":1}"""), Env(2, """{"n":2}""")];
        var writer = new StringWriter();
        NdjsonEventFormat.WriteAll(writer, events);

        NdjsonEventFormat.ReadAll(new StringReader(writer.ToString()))
            .Should().BeEquivalentTo(events, o => o.WithStrictOrdering());
    }

    [Fact]
    public void A_line_is_compact_single_line_json()
    {
        var line = NdjsonEventFormat.ToLine(Env(1, """{"n":5}"""));
        line.Should().NotContain("\n");
        line.Should().Contain("""
            "Kind":"k.v1"
            """);
    }

    [Fact]
    public void ToLine_rejects_a_null_event()
    {
        var act = () => NdjsonEventFormat.ToLine(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void FromLine_rejects_a_null_or_empty_line(string? line)
    {
        var act = () => NdjsonEventFormat.FromLine(line!);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void FromLine_fails_loud_when_the_line_is_the_json_null_literal()
    {
        // The JSON literal "null" parses to a null envelope; the format must reject it loudly, never return null.
        var act = () => NdjsonEventFormat.FromLine("null");
        act.Should().Throw<FormatException>().WithMessage("*did not deserialize*");
    }

    [Fact]
    public void FromLine_fails_loud_on_malformed_json()
    {
        var act = () => NdjsonEventFormat.FromLine("{ not valid json");
        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void WriteAll_rejects_a_null_writer_or_null_events()
    {
        var nullWriter = () => NdjsonEventFormat.WriteAll(null!, []);
        nullWriter.Should().Throw<ArgumentNullException>();

        var nullEvents = () => NdjsonEventFormat.WriteAll(new StringWriter(), null!);
        nullEvents.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void ReadAll_rejects_a_null_reader()
    {
        var act = () => NdjsonEventFormat.ReadAll(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void ReadAll_skips_blank_lines_between_events()
    {
        var a = NdjsonEventFormat.ToLine(Env(1, """{"n":1}"""));
        var b = NdjsonEventFormat.ToLine(Env(2, """{"n":2}"""));
        // A deliberate blank line in the middle must be SKIPPED, not parsed (parsing "" would throw).
        var text = a + "\n\n" + b + "\n";

        var events = NdjsonEventFormat.ReadAll(new StringReader(text));

        events.Select(e => e.Sequence).Should().Equal(1L, 2L);
    }

    [Fact]
    public void A_payload_with_newlines_and_quotes_round_trips_on_a_single_line()
    {
        // The payload is opaque text: raw newlines/quotes/tabs must be JSON-escaped INSIDE the line and never
        // split the NDJSON framing (one event = one physical line) — else ReadAll would mis-frame the trace.
        var env = Env(1, "line1\nline2 \"q\" \tend");
        var line = NdjsonEventFormat.ToLine(env);

        line.Should().NotContain("\n");
        NdjsonEventFormat.FromLine(line).Should().Be(env);
    }

    [Fact]
    public void WriteAll_terminates_every_line_with_LF_on_every_OS()
    {
        // The NDJSON trace and the cold archive are cross-OS determinism witnesses, so a line ends with LF and never
        // with the platform's Environment.NewLine (CRLF on Windows), which would give the same log different bytes
        // on different OSes.
        var writer = new StringWriter();
        NdjsonEventFormat.WriteAll(writer, [Env(1, """{"n":1}"""), Env(2, """{"n":2}""")]);

        writer.ToString().Should().Be(
            NdjsonEventFormat.ToLine(Env(1, """{"n":1}""")) + "\n" + NdjsonEventFormat.ToLine(Env(2, """{"n":2}""")) + "\n");
    }

    [Fact]
    public void ReadAll_reads_CRLF_terminated_lines()
    {
        // A trace that passed through a tool that rewrote its line endings (a Windows editor, a git checkout with
        // autocrlf) still reads back to the same events: the CR is part of the line ending, not of the JSON.
        EventEnvelope[] events = [Env(1, """{"n":1}"""), Env(2, """{"n":2}""")];
        var text = string.Concat(events.Select(e => NdjsonEventFormat.ToLine(e) + "\r\n"));

        NdjsonEventFormat.ReadAll(new StringReader(text)).Should().Equal(events);
    }

    [Fact]
    public void ReadAll_fails_on_a_whitespace_only_line_rather_than_skipping_it()
    {
        // Only an EMPTY line is skipped. A line holding only whitespace is not empty, so it is parsed and fails:
        // a stray space where an event should be is damage worth reporting, not a separator.
        var text = NdjsonEventFormat.ToLine(Env(1, """{"n":1}""")) + "\n   \n";

        var act = () => NdjsonEventFormat.ReadAll(new StringReader(text));

        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void A_non_UTC_offset_survives_the_round_trip()
    {
        // Envelope equality compares OccurredAt as an instant, so the offset is asserted on its own: a format that
        // normalized to UTC would keep the instant and lose the offset the producer recorded.
        var offset = new TimeSpan(5, 30, 0);
        var original = Env(1, """{"n":1}""") with { OccurredAt = new DateTimeOffset(2026, 6, 1, 17, 30, 0, offset) };

        var back = NdjsonEventFormat.FromLine(NdjsonEventFormat.ToLine(original));

        back.Should().Be(original);
        back.OccurredAt.Offset.Should().Be(offset);
    }
}
