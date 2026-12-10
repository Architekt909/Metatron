using CsCheck;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// ADR-0006 SynchronizedEventWriter — the synchronous, serialized writer mode. Concurrent callers driving a
/// not-thread-safe inner through the decorator produce a complete, contiguously-sequenced log (no lost or
/// torn appends); single-threaded behavior is an unchanged pass-through; and an inner-writer exception
/// propagates rather than being swallowed (the distinction from <see cref="ChannelEventSink"/>).
/// </summary>
public sealed class SynchronizedEventWriterTests
{
    private static EventData Data(int i) => new()
    {
        StreamId = "s",
        Kind = "k.v1",
        Payload = $$"""{"i":{{i}}}""",
        SchemaVersion = 1,
    };

    [Fact]
    public void Rejects_a_null_inner_writer()
    {
        var act = () => new SynchronizedEventWriter(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Concurrent_appends_over_a_not_thread_safe_inner_are_complete_and_contiguously_sequenced()
    {
        const int writers = 8;
        const int perWriter = 500;
        const int total = writers * perWriter;

        var inner = new NotThreadSafeEventWriter();
        var writer = new SynchronizedEventWriter(inner);

        // Fan out to real threads (not the thread pool) so the appends genuinely contend for the lock.
        var threads = Enumerable.Range(0, writers).Select(w => new Thread(() =>
        {
            for (var i = 0; i < perWriter; i++)
                writer.Append(Data(w * perWriter + i));
        })).ToArray();
        foreach (var t in threads) t.Start();
        foreach (var t in threads) t.Join();

        inner.ConcurrencyViolationDetected.Should().BeFalse("the wrapper must serialize callers so the inner is never entered concurrently");
        inner.Events.Should().HaveCount(total, "every append must land — none lost");
        // Sequences are exactly 1..total with no gaps and no duplicates: the read-modify-write was never torn.
        inner.Events.Select(e => e.Sequence).Should().Equal(Enumerable.Range(1, total).Select(i => (long)i));
    }

    [Fact]
    public void Single_threaded_behavior_is_an_unchanged_pass_through()
    {
        // Against a real (thread-safe) store, wrapping changes nothing observable: same envelopes, same order,
        // same contiguous 1-based sequence, and the returned envelope is exactly what the inner produced.
        var inner = new InMemoryEventLog(new ManualClock(default), new MonotonicIdGenerator());
        var writer = new SynchronizedEventWriter(inner);

        var returned = Enumerable.Range(0, 5).Select(i => writer.Append(Data(i))).ToList();

        returned.Select(e => e.Sequence).Should().Equal(1L, 2L, 3L, 4L, 5L);
        returned.Should().BeEquivalentTo(inner.ReadFrom(), o => o.WithStrictOrdering());
    }

    [Fact]
    public void An_inner_writer_exception_propagates_and_is_not_swallowed()
    {
        var writer = new SynchronizedEventWriter(new ThrowingEventWriter());

        var act = () => writer.Append(Data(0));

        act.Should().Throw<InvalidOperationException>().WithMessage("simulated writer failure");
    }

    [Fact]
    public void The_lock_is_released_after_a_failure_so_later_appends_still_succeed()
    {
        // A throw must exit the lock (the `lock` block guarantees release) — otherwise the next caller would
        // deadlock. Prove it by recovering: append succeeds after a forced failure on the same instance.
        var inner = new FlakyEventWriter();
        var writer = new SynchronizedEventWriter(inner);

        var failing = () => writer.Append(Data(0));
        failing.Should().Throw<InvalidOperationException>();

        var ok = writer.Append(Data(1)); // would deadlock/hang if the lock were not released on throw
        ok.Sequence.Should().Be(1L);
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Property_any_thread_count_yields_a_complete_contiguous_log()
    {
        // For an arbitrary number of threads each doing an arbitrary number of appends, the serialized log is
        // always exactly 1..N with no losses, gaps, or duplicates, and the inner is never entered concurrently.
        var gen =
            from threads in Gen.Int[1, 8]
            from perThread in Gen.Int[0, 60]
            select (threads, perThread);

        gen.Sample(x =>
        {
            var inner = new NotThreadSafeEventWriter();
            var writer = new SynchronizedEventWriter(inner);

            var threads = Enumerable.Range(0, x.threads).Select(_ => new Thread(() =>
            {
                for (var i = 0; i < x.perThread; i++)
                    writer.Append(Data(i));
            })).ToArray();
            foreach (var t in threads) t.Start();
            foreach (var t in threads) t.Join();

            var expected = x.threads * x.perThread;
            return !inner.ConcurrencyViolationDetected
                && inner.Events.Count == expected
                && inner.Events.Select(e => e.Sequence).SequenceEqual(Enumerable.Range(1, expected).Select(i => (long)i));
        });
    }

    /// <summary>Throws on its first append, then behaves like a minimal in-order writer — to test lock release on throw.</summary>
    private sealed class FlakyEventWriter : IEventWriter
    {
        private long _sequence;
        private bool _thrown;

        public EventEnvelope Append(EventData data, long expectedStreamVersion) => Append(data);

        public IReadOnlyList<EventEnvelope> Append(IReadOnlyList<EventData> batch)
        {
            var envelopes = new EventEnvelope[batch.Count];
            for (var i = 0; i < batch.Count; i++)
                envelopes[i] = Append(batch[i]);
            return envelopes;
        }

        public EventEnvelope Append(EventData data)
        {
            if (!_thrown)
            {
                _thrown = true;
                throw new InvalidOperationException("first append fails");
            }

            _sequence++;
            return new EventEnvelope
            {
                Id = "evt",
                Sequence = _sequence,
                OccurredAt = default,
                StreamId = data.StreamId,
                Kind = data.Kind,
                Payload = data.Payload,
                SchemaVersion = data.SchemaVersion,
            };
        }
    }
}
