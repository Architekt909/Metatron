using CsCheck;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Expected-version (optimistic concurrency) append, Metatron ADR-0013: the check and the append are one
/// atomic unit; a mismatch throws <see cref="ConcurrencyException"/> (expected vs actual) and changes
/// nothing; version 0 means "the stream must not exist yet"; plain appends keep last-write-wins; SQLite
/// and the in-memory log behave identically; and under contention exactly one of N conflicting appends at
/// the same expected version wins.
/// </summary>
public sealed class ExpectedVersionAppendTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(string stream, int i, int schemaVersion = 1) => new()
    {
        StreamId = stream,
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{i}}}""",
        SchemaVersion = schemaVersion,
    };

    private static InMemoryEventLog NewLog() => new(new ManualClock(Origin), new MonotonicIdGenerator());

    // Stream-version tracking, version 0, a stale expectation and advancing by one are cross-implementation contract
    // cases (Contracts.EventStoreContractTests). This file keeps what the contract does not state: the cross-stream
    // and plain-append interplay, argument and decorator behaviour, and the SQLite rollback and contention cases.

    [Fact]
    public void An_expected_version_is_judged_against_its_own_streams_head_only()
    {
        var log = NewLog();
        log.Append(Data("a", 1)); // sequence 1
        log.Append(Data("b", 1)); // sequence 2
        log.Append(Data("a", 2)); // sequence 3

        // "b"'s version is the sequence of its last event (2), however much traffic other streams add after it, so
        // expecting 2 succeeds and the new event takes the next global sequence.
        log.Append(Data("b", 2), expectedStreamVersion: 2).Sequence.Should().Be(4);
        log.StreamVersion("b").Should().Be(4);
    }

    [Fact]
    public void Plain_appends_keep_last_write_wins_and_interoperate_with_guarded_ones()
    {
        var log = NewLog();
        log.Append(Data("a", 1), expectedStreamVersion: 0);
        log.Append(Data("a", 2)); // plain append never checks
        log.Append(Data("a", 3), expectedStreamVersion: 2);

        log.StreamVersion("a").Should().Be(3);
    }

    [Fact]
    public void Negative_expectations_are_rejected_up_front()
    {
        var log = NewLog();
        var act = () => log.Append(Data("a", 1), expectedStreamVersion: -1);
        act.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("expectedStreamVersion")
            .Which.ActualValue.Should().Be(-1L);
        log.LastSequence.Should().Be(0, "a refused expectation appends nothing");
    }

    [Fact]
    public void Sqlite_behaves_identically_including_the_no_trace_failure()
    {
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator(), password: "ev-test");

        temp.Store.Append(Data("a", 1), expectedStreamVersion: 0);
        temp.Store.Append(Data("a", 2), expectedStreamVersion: 1);

        var stale = () => temp.Store.Append(Data("a", 3), expectedStreamVersion: 1);
        var ex = stale.Should().Throw<ConcurrencyException>().Which;
        ex.ExpectedStreamVersion.Should().Be(1);
        ex.ActualStreamVersion.Should().Be(2);

        // The rolled-back transaction leaves no trace: same version, same head, contiguous sequences.
        temp.Store.StreamVersion("a").Should().Be(2);
        temp.Store.LastSequence.Should().Be(2);
        temp.Store.Append(Data("a", 3), expectedStreamVersion: 2).Sequence.Should().Be(3);
    }

    [Fact]
    public void Under_contention_exactly_one_of_n_conflicting_sqlite_appends_wins()
    {
        const int contenders = 8;
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        temp.Store.Append(Data("a", 0)); // stream at version 1

        var wins = 0;
        var conflicts = 0;
        // Any exception other than the expected ConcurrencyException escapes the worker and fails the test.
        Soak.RunWorkers(contenders, i =>
        {
            try
            {
                temp.Store.Append(Data("a", i), expectedStreamVersion: 1);
                Interlocked.Increment(ref wins);
            }
            catch (ConcurrencyException)
            {
                Interlocked.Increment(ref conflicts);
            }
        });

        wins.Should().Be(1, "the atomic check-and-insert admits exactly one append at any given version");
        conflicts.Should().Be(contenders - 1);
        temp.Store.StreamVersion("a").Should().Be(2);
    }

    [Fact]
    public void The_synchronized_decorator_forwards_the_guarded_append_and_its_failure()
    {
        var writer = new SynchronizedEventWriter(NewLog());

        writer.Append(Data("a", 1), expectedStreamVersion: 0).Sequence.Should().Be(1);

        var stale = () => writer.Append(Data("a", 2), expectedStreamVersion: 0);
        stale.Should().Throw<ConcurrencyException>()
            .Where(e => e.StreamId == "a" && e.ExpectedStreamVersion == 0 && e.ActualStreamVersion == 1);
    }

    [Fact]
    public void Stream_version_does_not_regress_after_a_prefix_truncation()
    {
        // ADR-0033: StreamVersion is the position (sequence) of the stream's last event, which is
        // MONOTONIC. A retained event must keep the same version after older events below it are physically
        // dropped (ADR-0007 scavenge) — a COUNT(*) would shrink and make a stale expected-version retry pass
        // spuriously (or a fresh one fail with a bogus ConcurrencyException). Enter through the public surface:
        // Append → Maintenance.TruncateBelow → StreamVersion / expected-version Append.
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());

        // Six appends to one stream.
        for (var i = 1; i <= 6; i++)
            temp.Store.Append(Data("s", i));

        var versionBefore = temp.Store.StreamVersion("s");
        versionBefore.Should().Be(6, "the stream's last event is at sequence 6");

        // Drop the first four events (keep sequence >= 5). coveredThroughSequence: 4 satisfies the scavenge guard.
        var removed = temp.Store.Maintenance.TruncateBelow(keepFromSequence: 5, coveredThroughSequence: 4);
        removed.Should().Be(4);

        // Two events remain, so a version computed as COUNT(*) would read 2; the version stays at 6.
        temp.Store.StreamVersion("s").Should().Be(versionBefore,
            "truncating a prefix must not lower the stream's logical version");

        // And the concurrency contract still holds against the true (post-truncation) version: an append at the
        // retained head's version succeeds, and a stale lower expectation is rejected — never silently accepted.
        var stale = () => temp.Store.Append(Data("s", 7), expectedStreamVersion: 2);
        stale.Should().Throw<ConcurrencyException>("version 2 no longer exists — it was the pre-truncation count");

        temp.Store.Append(Data("s", 7), expectedStreamVersion: 6).Sequence.Should().Be(7);
        temp.Store.StreamVersion("s").Should().Be(7);
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Property_exactly_one_winner_at_any_version_for_any_contention()
    {
        // Invariant (ADR-0013): with the stream at version k, N concurrent appends all expecting k produce
        // exactly one success and N-1 ConcurrencyExceptions, leaving the stream at k+1 — for ANY k and N.
        var gen =
            from priorEvents in Gen.Int[0, 10]
            from contenders in Gen.Int[1, 8]
            select (priorEvents, contenders);

        gen.Sample(t =>
        {
            var (priorEvents, contenders) = t;
            var log = NewLog();
            for (var i = 0; i < priorEvents; i++)
                log.Append(Data("a", i));

            var wins = 0;
            var conflicts = 0;
            Soak.RunWorkers(contenders, i =>
            {
                try
                {
                    log.Append(Data("a", 100 + i), expectedStreamVersion: priorEvents);
                    Interlocked.Increment(ref wins);
                }
                catch (ConcurrencyException)
                {
                    Interlocked.Increment(ref conflicts);
                }
            });

            return wins == 1
                && conflicts == contenders - 1
                && log.StreamVersion("a") == priorEvents + 1;
        });
    }
}
