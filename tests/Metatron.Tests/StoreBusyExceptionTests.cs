using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// ADR-0062 — terminal write-lock contention surfaces as the typed, retryable <see cref="StoreBusyException"/>,
/// distinct from a corruption error and from a stale-version <see cref="ConcurrencyException"/>. Deterministic
/// and fast: a second connection holds the write lock and the store is configured with <c>BusyTimeoutMs = 0</c> and a
/// 1 s managed retry, so the contended append gives up after that one second instead of waiting out the 30 s
/// default budget.
/// </summary>
public sealed class StoreBusyExceptionTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int i) => new()
    {
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{i}}}""",
        SchemaVersion = 1,
    };

    private static SqliteDatabaseOptions FailFast(string dbFile) => new()
    {
        DataSource = dbFile,
        Pooling = false,
        AllowUnencryptedAtRest = true,
        BusyTimeoutMs = 0, // SQLite's native handler gives up immediately under contention
        // Microsoft.Data.Sqlite ALSO retries SQLITE_BUSY in managed code up to the connection's DefaultTimeout
        // (30 s by default). Cap it at 1 s via the per-connection hook so the terminal-busy path is exercised
        // fast and deterministically here — this is a TEST knob, not a store behavior change.
        OnConnectionOpened = connection => connection.DefaultTimeout = 1,
    };

    [Fact]
    public void A_write_blocked_by_another_connections_held_lock_throws_the_typed_StoreBusyException()
    {
        using var path = new TempDbPath();
        var options = FailFast(path.DbFile);

        using var store = new SqliteEventStore(new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator());
        store.Append(Data(0)); // materialize the schema, then leave the writer idle

        // A SECOND connection to the same file holds the write lock: BEGIN IMMEDIATE takes the reserved lock and
        // the write keeps it until we dispose the transaction.
        using var blocker = new SqliteConnectionFactory(options).Open();
        using var blockerTx = blocker.BeginTransaction(deferred: false);
        using (var write = blocker.CreateCommand())
        {
            write.Transaction = blockerTx;
            write.CommandText = "CREATE TABLE IF NOT EXISTS _probe (x);";
            write.ExecuteNonQuery();
        }

        // The store's append cannot take the write lock and, with no wait budget, surfaces the typed, retryable
        // StoreBusyException — never a raw SqliteException leaking "database is locked".
        var act = () => store.Append(Data(1));
        var busy = act.Should().Throw<StoreBusyException>().Which;
        busy.Message.Should().Contain("contention");

        // It is a TimeoutException (the budget elapsed), so a caller that catches timeouts still catches it, but the
        // precise type lets a consumer catch "retry me" without also catching unrelated timeouts.
        busy.Should().BeAssignableTo<TimeoutException>();
    }

    [Fact]
    public void StoreBusyException_is_distinct_from_a_corruption_error()
    {
        // A genuinely non-database file is NOT contention: opening/using it must surface as some OTHER error, never
        // a StoreBusyException — proving "busy" and "corrupt" no longer look identical to a consumer (ADR-0062).
        using var path = new TempDbPath();
        File.WriteAllBytes(path.DbFile, "this is not a sqlite database"u8.ToArray());

        var act = () =>
        {
            using var store = new SqliteEventStore(
                new SqliteConnectionFactory(FailFast(path.DbFile)), new ManualClock(Origin), new MonotonicIdGenerator());
            store.Append(Data(0));
        };

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Could not open the Metatron database*")
            .Which.Should().NotBeOfType<StoreBusyException>();
    }
}
