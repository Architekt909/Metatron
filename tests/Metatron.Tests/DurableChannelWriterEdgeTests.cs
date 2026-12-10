using System.Globalization;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The async durable writer's edges (Metatron ADR-0058) that the happy-path suite does not reach: usage errors throw at
/// the call site (the Task-based asynchronous pattern's rule — a misuse is not an I/O outcome to await), disposal waits
/// for the append in flight, a rejected append says it was not written, and no await in the writer needs the caller's
/// synchronization context — so a host that blocks on a returned task from a UI thread does not deadlock.
/// </summary>
public sealed class DurableChannelWriterEdgeTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static EventData Data(int i) => new()
    {
        StreamId = "s",
        Kind = "test.kind.v1",
        Payload = $$"""{"i":{{i}}}""",
        SchemaVersion = 1,
    };

    private static InMemoryEventLog NewLog() => new(new ManualClock(Origin), new MonotonicIdGenerator());

    [Fact]
    public void A_null_inner_writer_is_refused_at_construction()
    {
        var act = () => new DurableChannelWriter(null!);

        act.Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("writer");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_non_positive_capacity_is_refused_at_construction(int capacity)
    {
        // The writer's own guard is the contract: the channel library does not refuse a zero capacity by itself, and a
        // zero-slot queue would make every append wait for the drainer instead of buffering.
        var act = () => new DurableChannelWriter(NewLog(), capacity: capacity);

        act.Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("capacity");
    }

    [Fact]
    public async Task A_null_event_throws_at_the_call_site()
    {
        await using var writer = new DurableChannelWriter(NewLog());

        Action act = () => _ = writer.AppendAsync((EventData)null!);

        act.Should().Throw<ArgumentNullException>("a usage error must not be deferred into the returned task")
            .Which.ParamName.Should().Be("data");
    }

    [Fact]
    public async Task A_null_event_with_an_expected_version_throws_at_the_call_site()
    {
        await using var writer = new DurableChannelWriter(NewLog());

        Action act = () => _ = writer.AppendAsync(null!, expectedStreamVersion: 0);

        act.Should().Throw<ArgumentNullException>("a usage error must not be deferred into the returned task")
            .Which.ParamName.Should().Be("data");
    }

    [Fact]
    public async Task A_negative_expected_version_throws_at_the_call_site()
    {
        await using var writer = new DurableChannelWriter(NewLog());

        Action act = () => _ = writer.AppendAsync(Data(0), expectedStreamVersion: -1);

        act.Should().Throw<ArgumentOutOfRangeException>("a usage error must not be deferred into the returned task")
            .Which.ParamName.Should().Be("expectedStreamVersion");
    }

    [Fact]
    public async Task A_null_batch_throws_at_the_call_site()
    {
        await using var writer = new DurableChannelWriter(NewLog());

        Action act = () => _ = writer.AppendAsync((IReadOnlyList<EventData>)null!);

        act.Should().Throw<ArgumentNullException>("a usage error must not be deferred into the returned task")
            .Which.ParamName.Should().Be("batch");
    }

    [Fact]
    public async Task DisposeAsync_does_not_return_while_an_accepted_append_is_still_being_written()
    {
        using var inner = new GatedEventWriter();
        var writer = new DurableChannelWriter(inner);
        var append = writer.AppendAsync(Data(0));
        inner.Entered.Wait(Patience).Should().BeTrue("precondition: the drainer is inside the durable write");

        var disposal = writer.DisposeAsync().AsTask();

        disposal.IsCompleted.Should().BeFalse("disposal flushes: it waits for the append the drainer already accepted");
        inner.Release();
        await disposal;
        (await append).Sequence.Should().Be(1);
    }

    [Fact]
    public async Task An_append_rejected_by_disposal_says_the_event_was_not_written()
    {
        var writer = new DurableChannelWriter(NewLog());
        await writer.DisposeAsync();

        var act = async () => await writer.AppendAsync(Data(0));

        var rejected = (await act.Should().ThrowAsync<ObjectDisposedException>()).Which;
        rejected.ObjectName.Should().Be(nameof(DurableChannelWriter));
        rejected.Message.Should().Contain("The async writer was disposed before this append was enqueued; the event was not written.");
    }

    [Fact]
    public async Task An_append_waiting_for_a_free_slot_when_disposal_runs_says_the_event_was_not_written()
    {
        // Capacity 1: the drainer holds append 1 inside the durable write and append 2 fills the only slot, so append 3
        // waits for a slot. Disposal closes the queue under it: append 3 was never accepted, so it faults with the typed
        // refusal, while the two accepted appends still complete durably.
        using var inner = new GatedEventWriter();
        var writer = new DurableChannelWriter(inner, capacity: 1);
        var first = writer.AppendAsync(Data(1));
        inner.Entered.Wait(Patience).Should().BeTrue("precondition: the drainer has taken append 1 out of the queue");
        var second = writer.AppendAsync(Data(2));
        var third = writer.AppendAsync(Data(3));
        third.IsCompleted.Should().BeFalse("precondition: append 3 is waiting for a free slot");

        var disposal = writer.DisposeAsync().AsTask();

        var refused = async () => await third.WaitAsync(Patience);
        (await refused.Should().ThrowAsync<ObjectDisposedException>()).Which.Message
            .Should().Contain("The async writer was disposed before this append was enqueued; the event was not written.");
        inner.Release();
        await disposal.WaitAsync(Patience);
        (await first).Sequence.Should().Be(1);
        (await second).Sequence.Should().Be(2);
        inner.AppendedCount.Should().Be(2, "the refused append never reached the inner writer");
    }

    [Fact]
    public async Task Cancelling_an_append_waiting_for_a_free_slot_cancels_only_that_enqueue()
    {
        // Same backpressure set-up: append 3 waits for a slot. Its token cancels only that wait; the appends the writer
        // already accepted run to durable completion, and the cancelled one is never written.
        using var inner = new GatedEventWriter();
        await using var writer = new DurableChannelWriter(inner, capacity: 1);
        var first = writer.AppendAsync(Data(1));
        inner.Entered.Wait(Patience).Should().BeTrue("precondition: the drainer has taken append 1 out of the queue");
        var second = writer.AppendAsync(Data(2));
        using var cancellation = new CancellationTokenSource();
        var third = writer.AppendAsync(Data(3), cancellation.Token);
        third.IsCompleted.Should().BeFalse("precondition: append 3 is waiting for a free slot");

        await cancellation.CancelAsync();

        var cancelled = async () => await third.WaitAsync(Patience);
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
        inner.Release();
        (await first.WaitAsync(Patience)).Sequence.Should().Be(1);
        (await second.WaitAsync(Patience)).Sequence.Should().Be(2);
        inner.AppendedCount.Should().Be(2, "the cancelled append was never enqueued, so it was never written");
    }

    [Fact]
    public async Task A_second_DisposeAsync_is_a_no_op()
    {
        // An explicit DisposeAsync followed by `await using` disposes twice; the second call must return quietly, and
        // the writer stays disposed.
        var writer = new DurableChannelWriter(NewLog());
        await writer.DisposeAsync();

        var again = async () => await writer.DisposeAsync();

        await again.Should().NotThrowAsync();
        var append = async () => await writer.AppendAsync(Data(0));
        await append.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task A_failed_append_and_an_empty_batch_notify_nothing()
    {
        // The head is announced only for an append that committed something (ADR-0015). The last, successful append
        // shows the notifier is wired, so the empty record before it means the first two announced nothing.
        var heads = new List<long>();
        var log = NewLog();
        await using var writer = new DurableChannelWriter(log, new HeadRecorder(heads));

        var stale = async () => await writer.AppendAsync(Data(0), expectedStreamVersion: 5);
        await stale.Should().ThrowAsync<ConcurrencyException>();
        (await writer.AppendAsync([])).Should().BeEmpty();
        lock (heads)
            heads.Should().BeEmpty("neither the failed append nor the empty batch wrote an event");

        await writer.AppendAsync(Data(1));
        lock (heads)
            heads.Should().Equal(1L);
    }

    [Fact]
    public async Task AppendAsync_completes_for_a_caller_whose_synchronization_context_never_pumps()
    {
        // The append's wait for its own durable completion must not resume on the caller's (blocked) context.
        using var inner = new GatedEventWriter();
        await using var writer = new DurableChannelWriter(inner);
        var context = new NonPumpingSynchronizationContext();

        var append = context.RunInside(() => writer.AppendAsync(Data(0)));
        inner.Entered.Wait(Patience).Should().BeTrue("precondition: the append is still being written when its caller waits");
        inner.Release();

        var finished = await Task.WhenAny(append, Task.Delay(Patience));
        finished.Should().BeSameAs(append, "AppendAsync must not post its continuation to the caller's context");
        context.Posted.Should().Be(0);
    }

    [Fact]
    public async Task AppendAsync_waiting_for_a_free_slot_completes_for_a_caller_whose_synchronization_context_never_pumps()
    {
        // Capacity 1: the drainer holds append 1 inside the durable write, append 2 fills the only slot, so append 3's
        // enqueue must WAIT for a slot. That backpressure wait must not resume on the caller's (blocked) context either.
        using var inner = new GatedEventWriter();
        await using var writer = new DurableChannelWriter(inner, capacity: 1);
        var first = writer.AppendAsync(Data(1));
        inner.Entered.Wait(Patience).Should().BeTrue("precondition: the drainer has taken append 1 out of the queue");
        var second = writer.AppendAsync(Data(2));
        var context = new NonPumpingSynchronizationContext();

        var third = context.RunInside(() => writer.AppendAsync(Data(3)));
        third.IsCompleted.Should().BeFalse("precondition: append 3 is waiting for a free slot");
        inner.Release();

        var all = Task.WhenAll(first, second, third);
        var finished = await Task.WhenAny(all, Task.Delay(Patience));
        finished.Should().BeSameAs(all, "the slot wait must not post its continuation to the caller's context");
        (await third).Sequence.Should().Be(3);
        context.Posted.Should().Be(0);
    }

    [Fact]
    public async Task DisposeAsync_completes_for_a_caller_whose_synchronization_context_never_pumps()
    {
        using var inner = new GatedEventWriter();
        var writer = new DurableChannelWriter(inner);
        var append = writer.AppendAsync(Data(0));
        inner.Entered.Wait(Patience).Should().BeTrue("precondition: disposal will have to wait for the drainer");
        var context = new NonPumpingSynchronizationContext();

        var disposal = context.RunInside(() => writer.DisposeAsync().AsTask());
        inner.Release();

        var finished = await Task.WhenAny(disposal, Task.Delay(Patience));
        finished.Should().BeSameAs(disposal, "DisposeAsync must not post its continuation to the caller's context");
        await append;
        context.Posted.Should().Be(0);
    }

    // An IEventWriter whose appends block until the test releases them, so a test can hold the single drainer inside a
    // durable write and observe what the writer does meanwhile. Sequences are assigned in call order from 1.
    private sealed class GatedEventWriter : IEventWriter, IDisposable
    {
        private readonly ManualResetEventSlim _gate = new();
        private long _sequence;

        public ManualResetEventSlim Entered { get; } = new();

        public long AppendedCount => Interlocked.Read(ref _sequence);

        public void Release() => _gate.Set();

        public EventEnvelope Append(EventData data)
        {
            Entered.Set();
            _gate.Wait(Patience);
            var sequence = Interlocked.Increment(ref _sequence);
            return new EventEnvelope
            {
                Id = "evt-" + sequence.ToString(CultureInfo.InvariantCulture),
                Sequence = sequence,
                OccurredAt = Origin,
                StreamId = data.StreamId,
                Kind = data.Kind,
                Payload = data.Payload,
                SchemaVersion = data.SchemaVersion,
            };
        }

        public EventEnvelope Append(EventData data, long expectedStreamVersion) => Append(data);

        public IReadOnlyList<EventEnvelope> Append(IReadOnlyList<EventData> batch) => [.. batch.Select(data => Append(data))];

        public void Dispose()
        {
            _gate.Dispose();
            Entered.Dispose();
        }
    }

    // Records every head the writer announces, in order.
    private sealed class HeadRecorder(List<long> heads) : IEventNotifier
    {
        public void NotifyAppended(long headSequence)
        {
            lock (heads)
                heads.Add(headSequence);
        }

        public IDisposable Subscribe(Action<long> onAdvanced) => NoopDisposable.Instance;
    }
}
