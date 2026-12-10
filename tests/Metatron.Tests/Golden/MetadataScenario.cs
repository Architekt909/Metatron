namespace Metatron.Tests.Golden;

/// <summary>
/// The fixed event sequence behind the committed envelope-metadata golden (Metatron ADR-0011): every
/// combination of present/absent causality fields, including one envelope with none — whose NDJSON line
/// must stay byte-identical to the pre-0011 format (absent ⇒ null). Regenerated only via
/// <c>scripts/replay-baseline.*</c>.
/// </summary>
internal static class MetadataScenario
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    public static IReadOnlyList<EventEnvelope> Events { get; } =
    [
        // All three fields stamped — the full agent-tracing shape ("what run caused this, via what").
        new EventEnvelope
        {
            Id = "evt-1",
            Sequence = 1,
            OccurredAt = Origin,
            StreamId = "s",
            Kind = "test.n.v1",
            Payload = """{"n":1}""",
            SchemaVersion = 1,
            CorrelationId = "run-42",
            CausationId = "evt-0",
            Metadata = """{"agent":"demo"}""",
        },
        // Correlation only — the common "stamp the run, skip the rest" shape.
        new EventEnvelope
        {
            Id = "evt-2",
            Sequence = 2,
            OccurredAt = Origin.AddSeconds(1),
            StreamId = "s",
            Kind = "test.n.v1",
            Payload = """{"n":2}""",
            SchemaVersion = 1,
            CorrelationId = "run-42",
        },
        // No metadata at all — this line must serialize byte-identically to the pre-0011 format.
        new EventEnvelope
        {
            Id = "evt-3",
            Sequence = 3,
            OccurredAt = Origin.AddSeconds(2),
            StreamId = "s",
            Kind = "test.n.v1",
            Payload = """{"n":3}""",
            SchemaVersion = 1,
        },
        // Opaque metadata only.
        new EventEnvelope
        {
            Id = "evt-4",
            Sequence = 4,
            OccurredAt = Origin.AddSeconds(3),
            StreamId = "s",
            Kind = "test.n.v1",
            Payload = """{"n":4}""",
            SchemaVersion = 1,
            Metadata = """{"note":"backfilled"}""",
        },
    ];
}
