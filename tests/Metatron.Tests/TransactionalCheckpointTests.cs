using System.Globalization;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// ADR-0065 — the transactional checkpoint. <see cref="SqliteTransactionalProjectionPump"/> commits a
/// co-located read model's writes AND the checkpoint advance in ONE SQLite transaction, so a crash mid-page
/// rolls back BOTH (no half-applied page) and resume processes each event exactly once. The read model here is
/// a plain <c>counts</c> table in the store's own database.
/// </summary>
public sealed class TransactionalCheckpointTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private const string Projection = "read-model.counts";

    private static EventData Event(string stream) => new()
    {
        StreamId = stream,
        Kind = "test.tick.v1",
        Payload = "{}",
        SchemaVersion = 1,
    };

    private static void CreateCountsTable(SqliteConnectionFactory factory)
    {
        using var connection = factory.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS counts (stream TEXT PRIMARY KEY, n INTEGER NOT NULL);";
        cmd.ExecuteNonQuery();
    }

    private static long Count(SqliteConnectionFactory factory, string stream)
    {
        using var connection = factory.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT n FROM counts WHERE stream = $s;";
        cmd.Parameters.AddWithValue("$s", stream);
        var result = cmd.ExecuteScalar();
        return result is null or DBNull ? 0 : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    // The read-model fold: +1 to the event's stream, written through the pump's transaction context.
    private static void Increment(EventEnvelope @event, SqliteProjectionContext ctx)
    {
        using var cmd = ctx.Command();
        cmd.CommandText = "INSERT INTO counts (stream, n) VALUES ($s, 1) ON CONFLICT (stream) DO UPDATE SET n = n + 1;";
        cmd.Parameters.AddWithValue("$s", @event.StreamId);
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void Applies_the_read_model_and_advances_the_checkpoint_atomically()
    {
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true };
        var factory = new SqliteConnectionFactory(options);

        using var store = new SqliteEventStore(new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator());
        CreateCountsTable(factory);
        var checkpoints = new SqliteCheckpointStore(store);
        var pump = new SqliteTransactionalProjectionPump(store, checkpoints);

        store.Append(Event("a"));
        store.Append(Event("a"));
        store.Append(Event("b"));

        var head = pump.RunToHead(Projection, Increment);

        head.Should().Be(3);
        Count(factory, "a").Should().Be(2);
        Count(factory, "b").Should().Be(1);
        checkpoints.GetPosition(Projection).Should().Be(3);
    }

    [Fact]
    public void A_crash_mid_page_rolls_back_both_the_read_model_and_the_checkpoint_then_resume_is_exactly_once()
    {
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true };
        var factory = new SqliteConnectionFactory(options);

        using var store = new SqliteEventStore(new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator());
        CreateCountsTable(factory);
        var checkpoints = new SqliteCheckpointStore(store);
        var pump = new SqliteTransactionalProjectionPump(store, checkpoints);

        // Two events in one page. The apply writes 'a' (seq 1), then throws on 'b' (seq 2) — a simulated crash.
        store.Append(Event("a"));
        store.Append(Event("b"));

        var act = () => pump.RunToHead(Projection, (e, ctx) =>
        {
            if (e.Sequence == 2)
                throw new InvalidOperationException("simulated crash");
            Increment(e, ctx);
        });
        act.Should().Throw<InvalidOperationException>().WithMessage("*simulated crash*");

        // The page's transaction rolled back: 'a's write (already issued in the transaction) is gone AND the
        // checkpoint never advanced — the atomicity that makes processing exactly-once.
        Count(factory, "a").Should().Be(0, "the partially-applied page rolled back");
        Count(factory, "b").Should().Be(0);
        checkpoints.GetPosition(Projection).Should().Be(0, "the checkpoint did not advance past the failed page");

        // Resume cleanly: the durable checkpoint is still 0, so both events are re-read and applied EXACTLY ONCE
        // — 'a' is counted once, never double-counting the write the crashed run rolled back.
        var head = pump.RunToHead(Projection, Increment);
        head.Should().Be(2);
        Count(factory, "a").Should().Be(1);
        Count(factory, "b").Should().Be(1);
        checkpoints.GetPosition(Projection).Should().Be(2);
    }

    [Fact]
    public void Pumping_an_already_current_read_model_is_a_no_op()
    {
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true };
        var factory = new SqliteConnectionFactory(options);

        using var store = new SqliteEventStore(new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator());
        CreateCountsTable(factory);
        var checkpoints = new SqliteCheckpointStore(store);
        var pump = new SqliteTransactionalProjectionPump(store, checkpoints);

        store.Append(Event("a"));
        pump.RunToHead(Projection, Increment).Should().Be(1);

        var applied = 0;
        var head = pump.RunToHead(Projection, (e, ctx) => { applied++; Increment(e, ctx); });
        head.Should().Be(1);
        applied.Should().Be(0, "an already-current read model reads one empty page and applies nothing");
        Count(factory, "a").Should().Be(1);
    }

    [Fact]
    public void Rejects_null_arguments()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        var pump = new SqliteTransactionalProjectionPump(fixture.Store, new SqliteCheckpointStore(fixture.Store));
        ((Action)(() => pump.RunToHead(null!, (_, _) => { }))).Should().Throw<ArgumentException>().WithParameterName("projectionName");
        ((Action)(() => pump.RunToHead("p", null!))).Should().Throw<ArgumentNullException>().WithParameterName("apply");
        var checkpoints = new SqliteCheckpointStore(fixture.Store);
        ((Func<SqliteTransactionalProjectionPump>)(() => new SqliteTransactionalProjectionPump(null!, checkpoints)))
            .Should().Throw<ArgumentNullException>().WithParameterName("store");
        ((Func<SqliteTransactionalProjectionPump>)(() => new SqliteTransactionalProjectionPump(fixture.Store, null!)))
            .Should().Throw<ArgumentNullException>().WithParameterName("checkpoints");
    }
}
