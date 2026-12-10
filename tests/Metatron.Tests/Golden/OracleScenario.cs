namespace Metatron.Tests.Golden;

/// <summary>
/// The fixed, deterministic event sequence behind the committed replay-oracle golden (Metatron ADR-0002).
/// Constructed directly as envelopes (no DB) so it is reproducible; the golden NDJSON is regenerated from
/// this via <c>scripts/replay-baseline.*</c>.
/// </summary>
internal static class OracleScenario
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly int[] Ns = [3, 5, 7, 11, 13, 17];

    /// <summary>The expected sum of <c>n</c> a <c>SummingProjection</c> reaches after folding the scenario.</summary>
    public const long ExpectedSum = 3 + 5 + 7 + 11 + 13 + 17;

    /// <summary>
    /// The expected sum after folding only sequences 1..4 — the committed time-travel target (ADR-0009).
    /// </summary>
    public const long ExpectedSumThroughSequence4 = 3 + 5 + 7 + 11;

    public static IReadOnlyList<EventEnvelope> Events { get; } = Build();

    private static EventEnvelope[] Build()
    {
        var events = new EventEnvelope[Ns.Length];
        for (var i = 0; i < Ns.Length; i++)
        {
            events[i] = new EventEnvelope
            {
                Id = $"evt-{i + 1}",
                Sequence = i + 1,
                OccurredAt = Origin.AddSeconds(i),
                StreamId = "s",
                Kind = "test.n.v1",
                Payload = $$"""{"n":{{Ns[i]}}}""",
                SchemaVersion = 1,
            };
        }

        return events;
    }
}
