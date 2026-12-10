using Metatron.Testing;

namespace Metatron.Tests;

/// <summary>
/// The serializing decorator's head notification (Metatron ADR-0015 / ADR-0056) on the paths the plain-append tests do
/// not cover: an expected-version append notifies its head like any other successful append, a batch notifies once for
/// its last event, and an empty batch notifies nothing (and must not fail trying to).
/// </summary>
public sealed class SynchronizedEventWriterNotifyTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(string stream) => new() { StreamId = stream, Kind = "test.kind.v1", Payload = "{}", SchemaVersion = 1 };

    private static (SynchronizedEventWriter Writer, List<long> Heads) NewWriter()
    {
        var heads = new List<long>();
        var inner = new InMemoryEventLog(new ManualClock(Origin), new MonotonicIdGenerator());
        return (new SynchronizedEventWriter(inner, new RecordingNotifier(heads)), heads);
    }

    [Fact]
    public void An_expected_version_append_notifies_its_head()
    {
        var (writer, heads) = NewWriter();

        writer.Append(Data("a"), expectedStreamVersion: 0);
        writer.Append(Data("a"), expectedStreamVersion: 1);

        heads.Should().Equal(1L, 2L);
    }

    [Fact]
    public void A_batch_notifies_once_for_its_last_event()
    {
        var (writer, heads) = NewWriter();

        writer.Append([Data("a"), Data("b"), Data("a")]);

        heads.Should().Equal(3L);
    }

    [Fact]
    public void An_empty_batch_writes_nothing_and_notifies_nothing()
    {
        var (writer, heads) = NewWriter();

        writer.Append([]).Should().BeEmpty();

        heads.Should().BeEmpty();
    }

    private sealed class RecordingNotifier(List<long> heads) : IEventNotifier
    {
        public void NotifyAppended(long headSequence) => heads.Add(headSequence);

        public IDisposable Subscribe(Action<long> onAdvanced) => Fakes.NoopDisposable.Instance;
    }
}
