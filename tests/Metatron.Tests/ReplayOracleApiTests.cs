using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The public replay-oracle API itself (Metatron ADR-0019): trace round-trips, the human-readable
/// first-divergence diff (index + per-field expected/actual), declared volatility masking, the
/// golden-file workflow against an isolated anchor (never the real committed fixtures), and Fold's
/// reset-first contract.
/// </summary>
public sealed class ReplayOracleApiTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventEnvelope Event(long seq, string payload, string kind = "test.n.v1", string id = "evt") => new()
    {
        Id = $"{id}-{seq}",
        Sequence = seq,
        OccurredAt = Origin.AddSeconds(seq),
        StreamId = "s",
        Kind = kind,
        Payload = payload,
        SchemaVersion = 1,
    };

    [Fact]
    public void Traces_round_trip_through_the_public_api()
    {
        var events = new[] { Event(1, """{"n":1}"""), Event(2, """{"n":2}""") };

        var trace = ReplayOracle.ToTrace(events);
        ReplayOracle.FromTrace(trace).Should().BeEquivalentTo(events, o => o.WithStrictOrdering());
        trace.Should().EndWith("\n", "one envelope per line is the NDJSON contract");
    }

    [Fact]
    public void The_divergence_diff_names_the_index_and_every_differing_field()
    {
        var expected = new[] { Event(1, """{"n":1}"""), Event(2, """{"n":2}""") };
        var actual = new[] { Event(1, """{"n":1}"""), Event(2, """{"n":99}""") with { StreamId = "other" } };

        var assert = () => ReplayOracle.AssertEquivalent(expected, actual);

        var message = assert.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Contain("index 1")
            .And.Contain("Payload").And.Contain("{\"n\":2}").And.Contain("{\"n\":99}")
            .And.Contain("StreamId").And.Contain("'s'").And.Contain("'other'");
    }

    [Fact]
    public void A_length_divergence_is_reported_as_such()
    {
        var expected = new[] { Event(1, """{"n":1}""") };
        var actual = new[] { Event(1, """{"n":1}"""), Event(2, """{"n":2}""") };

        var assert = () => ReplayOracle.AssertEquivalent(expected, actual);

        assert.Should().Throw<InvalidOperationException>().Which.Message
            .Should().Contain("expected 1 event(s) but got 2");
    }

    [Fact]
    public void Volatility_masking_excludes_exactly_the_declared_fields()
    {
        // The LLM-output rule: same fold-relevant shape, nondeterministic payload content for one kind.
        var expected = new[] { Event(1, """{"answer":"alpha"}""", kind: "llm.replied.v1"), Event(2, """{"n":2}""") };
        var actual = new[] { Event(1, """{"answer":"beta"}""", kind: "llm.replied.v1") with { Id = "other-1" }, Event(2, """{"n":2}""") };

        var unmasked = () => ReplayOracle.AssertEquivalent(expected, actual);
        unmasked.Should().Throw<InvalidOperationException>("without a mask, every field asserts");

        var mask = new TraceMask { MaskIds = true, MaskedPayloadKinds = ["llm.replied.v1"] };
        ReplayOracle.AssertEquivalent(expected, actual, mask); // declared exclusions, nothing else

        var stillStrict = new[] { Event(2, """{"n":3}""") };
        var maskedButWrong = () => ReplayOracle.AssertEquivalent([Event(2, """{"n":2}""")], stillStrict, mask);
        maskedButWrong.Should().Throw<InvalidOperationException>("masking one kind must not weaken the rest");
    }

    [Fact]
    public void The_golden_workflow_verifies_and_diffs_against_an_isolated_anchor()
    {
        // Under METATRON_REBASELINE (the *Oracle*-filtered rebaseline script also runs this class) the
        // workflow REWRITES instead of diffing — the drift-throw assertions below don't apply there.
        if (GoldenFile.ShouldRebaseline)
            return;

        // An explicit caller anchor keeps this test away from the REAL committed fixtures.
        using var anchor = new TempAnchor();
        var events = new[] { Event(1, """{"n":1}"""), Event(2, """{"n":2}""") };
        GoldenFile.Write("api-test.ndjson", ReplayOracle.ToTrace(events), anchor.CallerFile);

        // Matching events verify clean and hand back the golden for folding.
        var golden = ReplayOracle.VerifyTrace("api-test.ndjson", events, callerFile: anchor.CallerFile);
        golden.Should().Equal(events);

        // Drifted events produce the first-divergence diff.
        var drifted = new[] { Event(1, """{"n":1}"""), Event(2, """{"n":3}""") };
        var verify = () => ReplayOracle.VerifyTrace("api-test.ndjson", drifted, callerFile: anchor.CallerFile);
        verify.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("index 1");

        // And the state-snapshot side: VerifyText pins consumer-serialized projection state.
        GoldenFile.Write("api-state.txt", "sum=3", anchor.CallerFile);
        GoldenFile.VerifyText("api-state.txt", "sum=3", anchor.CallerFile);
        var stateDrift = () => GoldenFile.VerifyText("api-state.txt", "sum=4", anchor.CallerFile);
        stateDrift.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("diverges at character");
    }

    [Fact]
    public void Fold_resets_the_projection_before_folding()
    {
        var dirty = new SummingProjection();
        dirty.Apply(Event(9, """{"n":100}"""));

        var folded = ReplayOracle.Fold(new[] { Event(1, """{"n":1}""") }, () => dirty);

        folded.Sum.Should().Be(1, "Fold must Reset first — replay always starts from empty (ADR-0001)");
    }

    /// <summary>A throwaway golden anchor directory, so API tests never touch committed fixtures.</summary>
    private sealed class TempAnchor : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "metatron-oracle-api-" + Path.GetRandomFileName());

        public string CallerFile => Path.Combine(_root, "FakeTests.cs");

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_root))
                    Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                // best-effort temp cleanup
            }
        }
    }
}
