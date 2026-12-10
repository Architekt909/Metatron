using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Concurrency stress for the O(1) head check (Metatron ADR-0025), mirroring
/// <see cref="VerifyIntegritySnapshotTests"/>: every append re-commits the head anchor atomically with the
/// row, so the log is internally consistent at every commit boundary. Therefore
/// <see cref="SqliteEventStore.VerifyHead"/> hammered from one thread while another appends must NEVER falsely
/// report a broken head — it reads the head row and the anchor against ONE pinned WAL snapshot, so it cannot
/// observe row-head N with anchor-head N+1. Opt-in via <c>[Trait("Category","Stress")]</c> so it stays out of
/// the fast pre-commit gate (it spins threads and runs many iterations).
/// </summary>
[Trait("Category", "Stress")]
public sealed class VerifyHeadStressTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int i) => new()
    {
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{i}}}""",
        SchemaVersion = 1,
    };

    [Fact]
    public void VerifyHead_never_falsely_breaks_on_an_intact_log_while_a_writer_appends_concurrently()
    {
        // Pooled read connections: VerifyHead runs on a separate connection, so a concurrent committed append is
        // visible mid-call — the exact path where an un-pinned two-read check could see a torn (row, anchor) pair.
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Password = "chain",
            Pooling = true,
        });
        using var store = new SqliteEventStore(
            factory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: new InMemoryKeyProvider());

        // Seed a non-empty log so the very first VerifyHead already has an anchor to check.
        for (var i = 1; i <= 20; i++)
            store.Append(Data(i));

        const int appends = 600;
        var appendFailure = (Exception?)null;
        var verifyFailure = (Exception?)null;
        var writer = new Thread(() =>
        {
            try
            {
                for (var i = 0; i < appends; i++)
                    store.Append(Data(i));
            }
            catch (Exception ex)
            {
                appendFailure = ex;
            }
        });

        writer.Start();

        // Hammer VerifyHead while the writer races ahead. Every verdict must be intact — the log is internally
        // consistent at every commit boundary, so any false break is the snapshot-isolation bug. The head
        // sequence must also be monotonic non-decreasing as observed (it can only grow under an append-only log).
        var verifications = 0;
        long lastSeen = 0;
        try
        {
            while (writer.IsAlive)
            {
                var head = store.VerifyHead();
                head.IsIntact.Should().BeTrue(
                    $"an intact, atomically-anchored log must verify clean under concurrent appends (status {head.Status}, failure {head.Failure})");
                head.HeadSequence.Should().BeGreaterThanOrEqualTo(lastSeen, "an append-only head never regresses");
                lastSeen = head.HeadSequence;
                verifications++;
            }
        }
        catch (Exception ex)
        {
            verifyFailure = ex;
        }

        writer.Join(); // join BEFORE asserting so no worker outlives the test and faults are surfaced
        appendFailure.Should().BeNull("the concurrent writer must not fault");
        verifyFailure.Should().BeNull("VerifyHead must not have thrown or mis-verified during the race");
        verifications.Should().BeGreaterThan(0, "VerifyHead must run at least once while the writer is alive");

        // Final state is intact and the head advanced to the full count.
        var final = store.VerifyHead();
        final.IsIntact.Should().BeTrue();
        final.HeadSequence.Should().Be(20 + appends);
    }

    [Fact]
    public void Concurrent_VerifyHead_and_VerifyIntegrity_both_stay_clean_under_a_writer()
    {
        // Two independent readers (the O(1) head check and the full walk) race a writer. Neither may ever return
        // a broken verdict on an always-consistent log — they pin their own snapshots independently.
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Password = "chain",
            Pooling = true,
        });
        using var store = new SqliteEventStore(
            factory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: new InMemoryKeyProvider());
        for (var i = 1; i <= 15; i++)
            store.Append(Data(i));

        const int appends = 400;
        var headChecks = 0;
        var walkChecks = 0;

        // The writer cancels this when it stops; the readers poll it (a plain bool is not guaranteed to be seen).
        using var writerDone = new CancellationTokenSource();

        // Halfway through, the writer waits until both readers have checked at least once, so each reader overlaps the
        // writes however the threads are scheduled.
        using var bothReadersRan = new CountdownEvent(2);

        Soak.RunWorkers(3, worker =>
        {
            if (worker == 0)
            {
                try
                {
                    for (var i = 0; i < appends; i++)
                    {
                        if (i == appends / 2 && !bothReadersRan.Wait(TimeSpan.FromSeconds(30)))
                            throw new TimeoutException("A reader never ran while the writer was appending.");
                        store.Append(Data(i));
                    }
                }
                finally
                {
                    writerDone.Cancel();
                }

                return;
            }

            var signalled = false;
            while (!writerDone.IsCancellationRequested)
            {
                if (worker == 1)
                {
                    store.VerifyHead().IsIntact.Should().BeTrue("VerifyHead must never falsely break on an intact log");
                    Interlocked.Increment(ref headChecks);
                }
                else
                {
                    store.VerifyIntegrity().IsValid.Should().BeTrue("VerifyIntegrity must never falsely break on an intact log");
                    Interlocked.Increment(ref walkChecks);
                }

                if (!signalled)
                {
                    signalled = true;
                    bothReadersRan.Signal();
                }
            }
        });

        headChecks.Should().BePositive("the head check ran while the writer was appending");
        walkChecks.Should().BePositive("the full walk ran while the writer was appending");
        store.VerifyHead().IsIntact.Should().BeTrue();
        store.VerifyIntegrity().IsValid.Should().BeTrue();
    }
}
