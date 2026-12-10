namespace Metatron.Tests.Fakes;

/// <summary>An <see cref="IEventWriter"/> that always throws — to prove the sink degrades, not crashes.</summary>
internal sealed class ThrowingEventWriter : IEventWriter
{
    public EventEnvelope Append(EventData data) =>
        throw new InvalidOperationException("simulated writer failure");

    public EventEnvelope Append(EventData data, long expectedStreamVersion) =>
        throw new InvalidOperationException("simulated writer failure");

    public IReadOnlyList<EventEnvelope> Append(IReadOnlyList<EventData> batch) =>
        throw new InvalidOperationException("simulated writer failure");
}
