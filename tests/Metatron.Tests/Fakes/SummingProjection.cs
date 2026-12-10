using System.Text.Json;
using Metatron.Projections;

namespace Metatron.Tests.Fakes;

/// <summary>
/// A trivial inspectable <see cref="IProjection"/> for replay tests: sums the integer <c>n</c> from each
/// event's JSON payload and records the sequences it folded.
/// </summary>
internal sealed class SummingProjection : IProjection
{
    public string Name => "test.sum";

    public long Position { get; private set; }

    public long Sum { get; private set; }

    public List<long> AppliedSequences { get; } = [];

    public void Reset()
    {
        Position = 0;
        Sum = 0;
        AppliedSequences.Clear();
    }

    public void Apply(EventEnvelope @event)
    {
        using var doc = JsonDocument.Parse(@event.Payload);
        Sum += doc.RootElement.GetProperty("n").GetInt64();
        Position = @event.Sequence;
        AppliedSequences.Add(@event.Sequence);
    }
}
