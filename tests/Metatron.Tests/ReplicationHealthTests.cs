using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The replication-health surface (Metatron ADR-0030): <see cref="SqliteEventStore.GetReplicationStatus"/>
/// reports null when replication is off, reaches caught-up (durable == local, lag zero) once the pump drains,
/// and surfaces a background pump fault without ever disturbing the (synchronously durable) append path.
/// </summary>
public sealed class ReplicationHealthTests
{
    private static readonly DateTimeOffset Origin = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // The background pump is best-effort async: under a saturated parallel suite its Task is CPU-starved and
    // drains the 50 appended events' frames more slowly (normally it catches up in well under a second). This
    // is wall-clock patience for that worst-case scheduling, NOT a weakened assertion — every field below is
    // still checked exactly. Matches FaultSurfaceTimeout's parallel-suite-starvation headroom.
    private static readonly TimeSpan CatchUpTimeout = TimeSpan.FromSeconds(30);

    // A PERSISTENT replication fault now surfaces only after the pump exhausts its bounded transient-fault retries
    // (a transient sink/IO hiccup must not be instantly terminal), so the fault watermark lands a couple of
    // seconds in, not instantly — allow generous headroom for that plus parallel-suite scheduling starvation.
    private static readonly TimeSpan FaultSurfaceTimeout = TimeSpan.FromSeconds(60);

    [Fact]
    public void Reports_null_when_replication_is_off()
    {
        using var db = new TempDbPath();
        using var store = new SqliteEventStore(
            new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = db.DbFile, Pooling = false, AllowUnencryptedAtRest = true }),
            new ManualClock(Origin), new MonotonicIdGenerator());

        store.GetReplicationStatus().Should().BeNull("no ReplicationSink is configured — not 'caught up', simply off");
    }

    [Fact]
    [Trait("Category", "Release")] // 19 s on the Mac, suite of 2026-11-09
    public async Task Reports_caught_up_after_the_pump_drains()
    {
        using var db = new TempDbPath();
        var sink = new InMemoryReplicationSink();
        var keys = new InMemoryKeyProvider();

        var options = new SqliteDatabaseOptions
        {
            DataSource = db.DbFile,
            Password = "health-pw",
            Pooling = false,
            ReplicationSink = sink,
        };

        await using var notifier = new EventNotifier();
        using var store = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            notifier: notifier, chainKeyProvider: keys, payloadKeyProvider: keys);

        for (var i = 0; i < 50; i++)
            store.Append(new EventData { StreamId = "s", Kind = "k.v1", Payload = """{"v":1}""", SchemaVersion = 1 });

        await ReplicationWait.UntilAsync(store, s => s.IsCaughtUp, CatchUpTimeout, "the pump should ship every appended event's frames");

        var status = store.GetReplicationStatus();
        status.Should().NotBeNull();
        status!.LastSequence.Should().Be(50);
        status.DurableSequence.Should().Be(50, "every appended event is durably shipped");
        status.Lag.Should().Be(0);
        status.IsCaughtUp.Should().BeTrue();
        status.IsFaulted.Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Release")] // 10 s on the Mac, suite of 2026-11-09
    public async Task Surfaces_a_replication_fault_without_disturbing_appends()
    {
        using var db = new TempDbPath();
        var keys = new InMemoryKeyProvider();

        const int seeded = 3;
        var seedOptions = new SqliteDatabaseOptions { DataSource = db.DbFile, Password = "health-pw", Pooling = false };
        using (var seed = new SqliteEventStore(
            new SqliteConnectionFactory(seedOptions), new ManualClock(Origin), new MonotonicIdGenerator("seed-"),
            chainKeyProvider: keys, payloadKeyProvider: keys))
        {
            for (var i = 0; i < seeded; i++)
                seed.Append(new EventData { StreamId = "s", Kind = "k.v1", Payload = """{"seed":1}""", SchemaVersion = 1 });
        }

        var options = new SqliteDatabaseOptions
        {
            DataSource = db.DbFile,
            Password = "health-pw",
            Pooling = false,
            ReplicationSink = new ThrowingReplicationSink(),
        };

        var notifier = new ManualWakeNotifier();
        using var store = ReplicationFixture.Open(options, keys, notifier);
        // The durable position reaches the seeded head only after the startup pass captured it, so every append below
        // falls in a counted pass.
        await ReplicationWait.UntilAsync(
            store, s => s.DurableSequence == seeded, CatchUpTimeout, "the first generation reaches the seeded head");

        // Appends MUST succeed even though the sink is down — replication is asynchronous and best-effort.
        for (var i = 0; i < 20; i++)
            store.Append(new EventData { StreamId = "s", Kind = "k.v1", Payload = """{"v":1}""", SchemaVersion = 1 });

        store.LastSequence.Should().Be(seeded + 20, "appends are synchronously durable regardless of the sink");
        store.VerifyIntegrity().IsValid.Should().BeTrue("the local ledger is intact despite the replication fault");

        for (var pass = 1; pass <= WalReplicationPump.MaxShipAttempts; pass++)
            await ReplicationFixture.AppendAndShipOnePassAsync(store, notifier, FaultSurfaceTimeout);

        var status = await ReplicationWait.UntilAsync(
            store, s => s.IsFaulted, FaultSurfaceTimeout,
            "the pump's fault must surface in the health status once the bounded retries are exhausted");

        status.IsFaulted.Should().BeTrue();
        status.FaultMessage.Should().Contain(ThrowingReplicationSink.Failure, "the health surface names the cause of the fault");
    }

    // A sink whose frame shipping always fails — to prove a replication fault surfaces in the health status and
    // never reaches the append path. The base put succeeds so the pump gets as far as shipping frames.
    private sealed class ThrowingReplicationSink() : DelegatingReplicationSink(new InMemoryReplicationSink())
    {
        public const string Failure = "durable sink is unreachable";

        public override Task AppendFramesAsync(string generation, ReadOnlyMemory<byte> frames, CancellationToken cancellationToken = default) =>
            throw new IOException(Failure);
    }
}
