using Metatron.Projections;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// L3 (Metatron ADR-0008): <see cref="SqliteCheckpointStore"/> against a real temp database (the reopen case
/// encrypted) —
/// migration #4 applies, the upsert cursor round-trips, checkpoints survive reopen, and the catch-up pump
/// resumes over SQLite exactly where it left off.
/// </summary>
public sealed class SqliteCheckpointStoreTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Returns_zero_when_never_stored_and_upserts_thereafter()
    {
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        var checkpoints = new SqliteCheckpointStore(temp.Store);

        checkpoints.GetPosition("p").Should().Be(0);
        checkpoints.SetPosition("p", 7);
        checkpoints.GetPosition("p").Should().Be(7);
        checkpoints.SetPosition("p", 9); // upsert: replace, don't accumulate
        checkpoints.GetPosition("p").Should().Be(9);
    }

    [Fact]
    public void Rejects_empty_names_and_negative_positions()
    {
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        var checkpoints = new SqliteCheckpointStore(temp.Store);

        ((Action)(() => checkpoints.GetPosition(""))).Should().Throw<ArgumentException>().WithParameterName("projectionName");
        ((Action)(() => checkpoints.SetPosition("", 1))).Should().Throw<ArgumentException>().WithParameterName("projectionName");
        ((Action)(() => checkpoints.SetPosition("p", -1))).Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("position").Which.ActualValue.Should().Be(-1L);
        checkpoints.GetPosition("p").Should().Be(0, "a refused position is never stored");
    }

    [Fact]
    public void Checkpoint_survives_reopening_an_encrypted_database()
    {
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Password = "checkpoint-test",
            Pooling = false,
        });
        var clock = new ManualClock(Origin);
        var ids = new MonotonicIdGenerator();

        using (var store = new SqliteEventStore(factory, clock, ids))
        {
            new SqliteCheckpointStore(store).SetPosition("p", 42);
        }

        using (var store = new SqliteEventStore(factory, clock, ids))
        {
            new SqliteCheckpointStore(store).GetPosition("p").Should().Be(42);
        }
    }

    [Fact]
    public void Pump_over_sqlite_resumes_across_reopen_without_reapplying_events()
    {
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Password = "pump-test",
            Pooling = false,
        });
        var clock = new ManualClock(Origin);
        var ids = new MonotonicIdGenerator();
        // The projection instance lives across both opens — the stand-in for consumer-durable state.
        var projection = new SummingProjection();

        using (var store = new SqliteEventStore(factory, clock, ids))
        {
            Append(store, 1, 2, 3);
            new CatchUpPump(store, new SqliteCheckpointStore(store), pageSize: 2).RunToHead(projection);
            projection.Sum.Should().Be(6);
        }

        using (var store = new SqliteEventStore(factory, clock, ids))
        {
            Append(store, 10, 20);
            var position = new CatchUpPump(store, new SqliteCheckpointStore(store), pageSize: 2).RunToHead(projection);

            position.Should().Be(5);
            projection.Sum.Should().Be(36);
            projection.AppliedSequences.Should().Equal(1, 2, 3, 4, 5); // resumed, never re-applied
        }
    }

    private static void Append(SqliteEventStore store, params int[] ns)
    {
        foreach (var n in ns)
            store.Append(new EventData { StreamId = "s", Kind = "test.n.v1", Payload = $$"""{"n":{{n}}}""", SchemaVersion = 1 });
    }
}
