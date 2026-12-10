using System.Runtime.CompilerServices;
using System.Text;
using Metatron.Projections;
using Metatron.Trace;

namespace Metatron.Testing;

/// <summary>
/// The replay oracle as a public API (Metatron ADR-0019): commit a recorded NDJSON trace as a golden;
/// CI fails the moment replay behavior drifts. Record with <see cref="ToTrace"/>, pin with
/// <see cref="VerifyTrace"/>, fold with <see cref="Fold"/>, and pin the resulting state with
/// <see cref="GoldenFile.VerifyText"/>. Honest scope: the oracle asserts <b>deterministic fold state</b> —
/// events in, projection state out, under injected ports (<see cref="ManualClock"/>,
/// <see cref="MonotonicIdGenerator"/>). It cannot assert consumer I/O or the content of
/// legitimately nondeterministic payloads (LLM output) — declare those with <see cref="TraceMask"/>
/// instead of weakening assertions.
/// </summary>
/// <remarks>
/// The trace format (one envelope per line, ADR-0002) is a compatibility contract with one frozen
/// evolution rule: fields are only ever added, always optional, omitted when null — absent means null
/// on read. A committed golden therefore stays byte-valid forever.
/// </remarks>
public static class ReplayOracle
{
    /// <summary>Serializes <paramref name="events"/> to the committed-golden NDJSON trace text.</summary>
    public static string ToTrace(IEnumerable<EventEnvelope> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var builder = new StringBuilder();
        foreach (var @event in events)
            builder.Append(NdjsonEventFormat.ToLine(@event)).Append('\n');
        return builder.ToString();
    }

    /// <summary>Parses NDJSON trace text back into envelopes (empty lines skipped).</summary>
    public static IReadOnlyList<EventEnvelope> FromTrace(string trace)
    {
        ArgumentNullException.ThrowIfNull(trace);
        return NdjsonEventFormat.ReadAll(new StringReader(trace));
    }

    /// <summary>
    /// The golden-trace workflow in one call: under <see cref="GoldenFile.ShouldRebaseline"/> commits
    /// <paramref name="events"/> as the new golden named <paramref name="name"/>; otherwise loads the
    /// committed golden, asserts it is equivalent to <paramref name="events"/> (first-divergence diff;
    /// <paramref name="mask"/> declares volatile fields) AND byte-stable per line (re-serializing each
    /// parsed line reproduces it exactly — the format contract). Returns the golden's events for folding.
    /// </summary>
    public static IReadOnlyList<EventEnvelope> VerifyTrace(
        string name,
        IReadOnlyList<EventEnvelope> events,
        TraceMask? mask = null,
        [CallerFilePath] string callerFile = "")
    {
        ArgumentNullException.ThrowIfNull(events);
        if (GoldenFile.ShouldRebaseline)
            GoldenFile.Write(name, ToTrace(events), callerFile);

        var goldenText = GoldenFile.Read(name, callerFile);
        var golden = FromTrace(goldenText);

        AssertEquivalent(golden, events, mask);

        // Byte stability per line: the trace format itself is the contract (ADR-0019).
        foreach (var raw in goldenText.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
                continue;
            var reserialized = NdjsonEventFormat.ToLine(NdjsonEventFormat.FromLine(line));
            if (!string.Equals(reserialized, line, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"Golden '{name}' line is not byte-stable through the trace format:\n  committed: {line}\n  reserialized: {reserialized}");
        }

        return golden;
    }

    /// <summary>
    /// Asserts two event sequences are equivalent under <paramref name="mask"/>, throwing a
    /// human-readable first-divergence diff (index, then each differing field with both values) —
    /// designed to be read straight from CI output.
    /// </summary>
    public static void AssertEquivalent(
        IReadOnlyList<EventEnvelope> expected,
        IReadOnlyList<EventEnvelope> actual,
        TraceMask? mask = null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);
        mask ??= TraceMask.None;

        var count = Math.Min(expected.Count, actual.Count);
        for (var i = 0; i < count; i++)
        {
            var want = mask.Apply(expected[i]);
            var got = mask.Apply(actual[i]);
            if (want != got)
                throw new InvalidOperationException($"Replay diverges at event index {i}:\n{Diff(want, got)}");
        }

        if (expected.Count != actual.Count)
        {
            throw new InvalidOperationException(
                $"Replay diverges in length: expected {expected.Count} event(s) but got {actual.Count}: " +
                $"first {(expected.Count < actual.Count ? "extra" : "missing")} event is at index {count}.");
        }
    }

    /// <summary>
    /// Folds <paramref name="events"/> through a fresh projection from <paramref name="projectionFactory"/>
    /// (after <see cref="IProjection.Reset"/>) and returns it — assert its state, or pin a serialized
    /// snapshot of it with <see cref="GoldenFile.VerifyText"/>.
    /// </summary>
    public static TProjection Fold<TProjection>(IEnumerable<EventEnvelope> events, Func<TProjection> projectionFactory)
        where TProjection : class, IProjection
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(projectionFactory);

        var projection = projectionFactory()
            ?? throw new InvalidOperationException("The projection factory returned null.");
        projection.Reset();
        foreach (var @event in events)
            projection.Apply(@event);
        return projection;
    }

    // One line per differing field, both values shown — the human-readable core of the divergence diff.
    private static string Diff(EventEnvelope expected, EventEnvelope actual)
    {
        var lines = new List<string>();
        Add("Id", expected.Id, actual.Id);
        Add("Sequence", expected.Sequence, actual.Sequence);
        Add("OccurredAt", expected.OccurredAt, actual.OccurredAt);
        Add("StreamId", expected.StreamId, actual.StreamId);
        Add("Kind", expected.Kind, actual.Kind);
        Add("Payload", expected.Payload, actual.Payload);
        Add("SchemaVersion", expected.SchemaVersion, actual.SchemaVersion);
        Add("CorrelationId", expected.CorrelationId, actual.CorrelationId);
        Add("CausationId", expected.CausationId, actual.CausationId);
        Add("Metadata", expected.Metadata, actual.Metadata);
        return string.Join('\n', lines);

        void Add<T>(string field, T want, T got)
        {
            if (!EqualityComparer<T>.Default.Equals(want, got))
                lines.Add($"  {field}: expected {Render(want)} but got {Render(got)}");
        }

        static string Render<T>(T value) => value is null ? "(null)" : $"'{value}'";
    }
}
