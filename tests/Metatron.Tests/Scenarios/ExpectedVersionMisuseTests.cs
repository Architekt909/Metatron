using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests.Scenarios;

/// <summary>
/// Optimistic-concurrency misuse + writer-reentrancy (ADR-0013 / ADR-0006). Asserts the
/// ACTUAL behavior of stale/racing expected-version appends (typed <see cref="ConcurrencyException"/> AND no
/// partial write lands) and of a re-entrant append from inside a notifier callback. Any potentially-hanging
/// path carries a BOUNDED timeout so a regression can never wedge the suite. Synthetic domain (ADR-0001).
/// </summary>
public sealed class ExpectedVersionMisuseTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    // A hard ceiling for anything that could deadlock: comfortably longer than the work, short enough that a
    // wedge fails fast instead of hanging the run.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private static EventData Data(string stream = "s") =>
        new() { StreamId = stream, Kind = "k", Payload = "{}", SchemaVersion = 1 };

    // ── Stale / wrong expected version: typed throw AND nothing partial lands ─────────────────────────────

    [Fact]
    public void An_expected_version_far_above_the_actual_is_rejected_with_both_versions_reported()
    {
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        temp.Store.Append(Data()); // version 1

        var tooHigh = () => temp.Store.Append(Data(), expectedStreamVersion: 999);

        tooHigh.Should().Throw<ConcurrencyException>()
            .Which.Should().Match<ConcurrencyException>(e => e.ExpectedStreamVersion == 999 && e.ActualStreamVersion == 1);
        temp.Store.LastSequence.Should().Be(1);
    }

    [Fact]
    public void Negative_expected_versions_are_rejected_before_any_write_on_both_implementations()
    {
        var mem = new InMemoryEventLog(new ManualClock(Origin), new MonotonicIdGenerator());
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());

        ((Action)(() => mem.Append(Data(), -1))).Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("expectedStreamVersion");
        ((Action)(() => temp.Store.Append(Data(), long.MinValue))).Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("expectedStreamVersion");

        mem.LastSequence.Should().Be(0);
        temp.Store.LastSequence.Should().Be(0);
    }

    [Fact]
    public void Under_real_contention_exactly_one_of_many_create_once_appends_wins_and_the_log_is_intact()
    {
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        const int racers = 16;

        var wins = 0;
        var conflicts = 0;
        Soak.RunWorkers(racers, _ =>
        {
            try
            {
                // Every worker tries to CREATE the same stream (expected version 0); exactly one can win.
                temp.Store.Append(Data(stream: "contended"), expectedStreamVersion: 0);
                Interlocked.Increment(ref wins);
            }
            catch (ConcurrencyException)
            {
                Interlocked.Increment(ref conflicts);
            }
        });

        wins.Should().Be(1, "create-once admits exactly one winner under any contention");
        conflicts.Should().Be(racers - 1);
        // No torn or duplicate rows: exactly the single winning append is in the log and it verifies.
        temp.Store.StreamVersion("contended").Should().Be(1);
        temp.Store.LastSequence.Should().Be(1);
        temp.Store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    // ── Reentrancy: a re-entrant append from a notifier callback (ADR-0006 footgun) ──────────────────────

    [Fact]
    public async Task A_reentrant_append_from_the_synchronized_writers_own_notify_does_not_deadlock_or_corrupt()
    {
        // The SynchronizedEventWriter notifies AFTER releasing its gate (by design), so a notifier callback
        // that appends AGAIN re-enters on a RELEASED lock — it must complete, not wedge. This pins that the
        // post-gate-notify ordering keeps the common "append a follow-up event in response" pattern safe.
        var inner = new InMemoryEventWriter();
        // Declared first so the notifier closure can capture it; assigned on the next line.
        SynchronizedEventWriter writer = null!;
        var notifier = new ReentrantNotifier(self =>
        {
            // Append exactly one follow-up, only in response to the FIRST append, to avoid infinite recursion.
            if (self.Reentered)
                return;
            self.Reentered = true;
            writer.Append(new EventData { StreamId = "followup", Kind = "k", Payload = "{}", SchemaVersion = 1 });
        });
        writer = new SynchronizedEventWriter(inner, notifier);

        // Bound the whole interaction without a blocking wait (xUnit1031): a reentrancy regression would
        // deadlock, and WhenAny against a timeout fails fast instead of hanging the suite.
        var append = Task.Run(() =>
            writer.Append(new EventData { StreamId = "primary", Kind = "k", Payload = "{}", SchemaVersion = 1 }));
        var winner = await Task.WhenAny(append, Task.Delay(Bound));

        winner.Should().BeSameAs(append, "a re-entrant append after the gate is released must not deadlock");
        await append; // surface any exception from the append itself
        // Both the primary and the follow-up landed, contiguously sequenced — no corruption, no lost append.
        inner.Events.Should().HaveCount(2);
        inner.Events.Select(e => e.Sequence).Should().Equal(new long[] { 1, 2 });
        inner.Events.Select(e => e.StreamId).Should().Equal("primary", "followup");
    }

    // A notifier whose NotifyAppended synchronously invokes a supplied callback — modelling a consumer that
    // reacts to "the log advanced" by appending again, on the SAME thread, inside the notify call. The
    // callback receives this notifier so it can read/set Reentered without a forward-declared closure.
    private sealed class ReentrantNotifier(Action<ReentrantNotifier> onNotify) : IEventNotifier
    {
        public bool Reentered { get; set; }

        public void NotifyAppended(long headSequence) => onNotify(this);

        public IDisposable Subscribe(Action<long> onAdvanced) => Fakes.NoopDisposable.Instance;
    }
}
