using System.Collections.Concurrent;
using System.Globalization;
using CsCheck;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The async, durable, throwing writer (Metatron ADR-0058): <see cref="DurableChannelWriter.AppendAsync(EventData, System.Threading.CancellationToken)"/>
/// completes only when the event is durably written, faults (never silently drops) on failure, preserves the
/// single-writer ordering/determinism of the synchronous path, and survives a failed append. The behaviours every
/// async writer shares (durable completion, sequencing, batches, guards, cancellation, disposal) run against this
/// writer over the SQLite store in <see cref="Contracts.DurableChannelAsyncWriterContractTests"/>; this class keeps
/// only what is specific to the channel writer.
/// </summary>
public sealed class DurableChannelWriterTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int i) => new()
    {
        StreamId = "s-" + (i % 3),
        Kind = "test.kind.v1",
        Payload = $$"""{"i":{{i}}}""",
        SchemaVersion = 1,
    };

    [Fact]
    public async Task A_failed_append_faults_its_own_task_and_the_drainer_keeps_serving()
    {
        await using var writer = new DurableChannelWriter(new FailOnceEventWriter());

        var first = async () => await writer.AppendAsync(Data(0));
        await first.Should().ThrowAsync<InvalidOperationException>().WithMessage("*boom*");

        // The single drainer survived the fault — the next append still completes durably.
        var second = await writer.AppendAsync(Data(1));
        second.Sequence.Should().Be(1, "the first accepted append after the failure gets sequence 1");
    }

    [Fact]
    public async Task AppendAsync_notifies_the_head_once_per_append_and_once_per_batch()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        var heads = new ConcurrentQueue<long>();
        await using var writer = new DurableChannelWriter(fixture.Store, new CallbackNotifier(heads.Enqueue));

        await writer.AppendAsync(Data(0));                    // notifies head 1
        await writer.AppendAsync(new[] { Data(1), Data(2) }); // notifies head 3 (once, not per-event)

        heads.Should().Equal(1L, 3L);
    }

    [Fact]
    public async Task DisposeAsync_flushes_every_enqueued_append_before_returning()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        var writer = new DurableChannelWriter(fixture.Store);
        var tasks = Enumerable.Range(0, 50).Select(i => writer.AppendAsync(Data(i))).ToArray();

        await writer.DisposeAsync();
        await Task.WhenAll(tasks);

        fixture.Store.LastSequence.Should().Be(50);
        tasks.Select(t => t.Result.Sequence).OrderBy(s => s)
            .Should().Equal(Enumerable.Range(1, 50).Select(i => (long)i));
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Property_concurrent_AppendAsync_yields_one_contiguous_gap_free_sequence()
    {
        // Many appends enqueued concurrently from the thread pool drain through the single writer, which assigns
        // a globally contiguous 1..N sequence with no gaps or duplicates — async preserves the determinism the
        // sync path guarantees (ADR-0058). The in-memory writer keeps the property fast and offline.
        Gen.Int[1, 40].Sample(n =>
        {
            var inner = new InMemoryEventLog(new ManualClock(Origin), new MonotonicIdGenerator());
            var writer = new DurableChannelWriter(inner);
            try
            {
                var tasks = Enumerable.Range(0, n)
                    .Select(i => Task.Run(async () => (await writer.AppendAsync(Data(i))).Sequence))
                    .ToArray();
                Task.WaitAll(tasks);
                return tasks.Select(t => t.Result).OrderBy(s => s)
                    .SequenceEqual(Enumerable.Range(1, n).Select(i => (long)i));
            }
            finally
            {
                writer.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    // An IEventWriter that throws on its FIRST append, then sequences in memory — to prove a failed durable
    // write faults only that append's task while the single drainer keeps serving every later one.
    private sealed class FailOnceEventWriter : IEventWriter
    {
        private readonly Lock _gate = new();
        private long _sequence;
        private bool _failed;

        public EventEnvelope Append(EventData data)
        {
            lock (_gate)
            {
                if (!_failed)
                {
                    _failed = true;
                    throw new InvalidOperationException("boom");
                }

                _sequence++;
                return new EventEnvelope
                {
                    Id = "evt-" + _sequence.ToString(CultureInfo.InvariantCulture),
                    Sequence = _sequence,
                    OccurredAt = default,
                    StreamId = data.StreamId,
                    Kind = data.Kind,
                    Payload = data.Payload,
                    SchemaVersion = data.SchemaVersion,
                };
            }
        }

        public EventEnvelope Append(EventData data, long expectedStreamVersion) => Append(data);

        public IReadOnlyList<EventEnvelope> Append(IReadOnlyList<EventData> batch)
        {
            var envelopes = new EventEnvelope[batch.Count];
            for (var i = 0; i < batch.Count; i++)
                envelopes[i] = Append(batch[i]);
            return envelopes;
        }
    }

    private sealed class CallbackNotifier(Action<long> onHead) : IEventNotifier
    {
        public void NotifyAppended(long headSequence) => onHead(headSequence);

        public IDisposable Subscribe(Action<long> onAdvanced) => Fakes.NoopDisposable.Instance;
    }
}
