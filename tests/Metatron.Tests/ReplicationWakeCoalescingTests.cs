using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The replication pump queues at most one ship pass however many appends wake it while a pass runs. One pass ships
/// everything committed so far, and each pass takes the store's write gate, so a queue of one pass per append would
/// only contend with appenders while shipping nothing new.
/// </summary>
public sealed class ReplicationWakeCoalescingTests
{
    private static readonly DateTimeOffset Origin = new(2026, 9, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    // Enough wakes that an uncoalesced queue is unmistakable next to the bound of one.
    private const int WakesDuringOnePass = 50;

    [Fact]
    public async Task Wakes_raised_while_a_ship_pass_runs_queue_at_most_one_more_pass()
    {
        using var db = new TempDbPath();
        var options = new SqliteDatabaseOptions
        {
            DataSource = db.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            ReplicationSink = new InMemoryReplicationSink(),
        };
        await using var notifier = new EventNotifier();
        using var store = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(), notifier: notifier);
        var pump = store.ReplicationPump!;

        using var passEntered = new ManualResetEventSlim();
        using var releasePass = new ManualResetEventSlim();
        var passes = 0;
        pump.BeforeShipPassForTests = () =>
        {
            if (Interlocked.Increment(ref passes) == 1)
            {
                passEntered.Set();
                releasePass.Wait(Patience);
            }
        };

        store.Append(new EventData { StreamId = "s", Kind = "k.v1", Payload = """{"n":1}""", SchemaVersion = 1 });
        passEntered.Wait(Patience).Should().BeTrue("precondition: the append woke the pump into a pass the seam holds open");

        // One delivered notification per wake: quiescing after each makes the notifier hand every head to the pump
        // separately rather than coalescing them itself, so the pump sees WakesDuringOnePass distinct wakes.
        for (var head = 2; head <= WakesDuringOnePass + 1; head++)
        {
            notifier.NotifyAppended(head);
            await notifier.QuiesceAsync();
        }

        pump.PendingWakesForTests.Should().Be(1, "every wake after the first is subsumed by the one pass already queued");
        releasePass.Set();
    }
}
