using System.Collections.Concurrent;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The SQLite append path's edges (Metatron ADR-0013 / ADR-0015 / ADR-0043 / ADR-0056 / ADR-0062 / ADR-0066 / ADR-0073)
/// that the happy-path and contract batteries do not reach: the batch overload's disposal, null-element, contention,
/// notification and close-race behaviour; the async twins' eager usage errors and off-pool execution; the fail-loud
/// sequence-prediction check; and the rule that an event-id collision is never mistaken for an idempotency-key one.
/// </summary>
public sealed class SqliteAppendEdgeTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static EventData Data(int n, string stream = "s") => new()
    {
        StreamId = stream,
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
    };

    private static SqliteConnectionFactory Factory(string dbFile) =>
        new(new SqliteDatabaseOptions { DataSource = dbFile, Pooling = false, AllowUnencryptedAtRest = true });

    private static SqliteEventStore Open(SqliteConnectionFactory factory, IEventNotifier? notifier = null, IIdGenerator? ids = null) =>
        new(factory, new ManualClock(Origin), ids ?? new MonotonicIdGenerator(), notifier: notifier);

    [Fact]
    public void A_batch_append_on_a_disposed_store_is_refused_even_when_empty()
    {
        using var path = new TempDbPath();
        var store = Open(Factory(path.DbFile));
        store.Dispose();

        var act = () => store.Append([]);

        act.Should().Throw<ObjectDisposedException>("a disposed store refuses every append, not only the ones that write");
    }

    [Fact]
    public void A_batch_holding_a_null_event_is_refused_naming_the_batch()
    {
        using var path = new TempDbPath();
        using var store = Open(Factory(path.DbFile));

        var act = () => store.Append([Data(1), null!]);

        act.Should().Throw<ArgumentNullException>()
            .WithMessage("The batch contains a null event.*")
            .Which.ParamName.Should().Be("batch");
        store.ReadFrom(0).Should().BeEmpty("the whole batch is rejected before anything is written");
    }

    [Fact]
    public void A_batch_blocked_by_another_connections_write_lock_throws_the_typed_StoreBusyException()
    {
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            BusyTimeoutMs = 0, // SQLite's native busy handler gives up at once
            OnConnectionOpened = connection => connection.DefaultTimeout = 1, // and the managed retry after one second
        };
        using var store = new SqliteEventStore(new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator());
        store.Append(Data(0));

        using var blocker = new SqliteConnectionFactory(options).Open();
        using var blockerTx = blocker.BeginTransaction(deferred: false);
        using (var write = blocker.CreateCommand())
        {
            write.Transaction = blockerTx;
            write.CommandText = "CREATE TABLE IF NOT EXISTS _probe (x);";
            write.ExecuteNonQuery();
        }

        var act = () => store.Append([Data(1), Data(2)]);

        act.Should().Throw<StoreBusyException>("batch contention is the same typed, retryable condition as single-append contention");
    }

    [Fact]
    public void A_batch_notifies_once_with_its_last_sequence()
    {
        using var path = new TempDbPath();
        var heads = new ConcurrentQueue<long>();
        using var store = Open(Factory(path.DbFile), new RecordingNotifier(heads.Enqueue));

        store.Append([Data(1), Data(2), Data(3)]);

        heads.Should().Equal(3L);
    }

    [Fact]
    public async Task A_batch_that_wins_the_write_gate_after_disposal_began_is_refused_and_writes_nothing()
    {
        // ADR-0043: once Dispose has begun closing, no append may commit — the replication pump's final flush must stay
        // the true tail. Disposal is held open deterministically by a notifier callback it must drain first (ADR-0049).
        using var path = new TempDbPath();
        var factory = Factory(path.DbFile);
        using var callbackEntered = new ManualResetEventSlim();
        using var releaseCallback = new ManualResetEventSlim();
        await using var notifier = new EventNotifier();
        using var subscription = notifier.Subscribe(_ =>
        {
            callbackEntered.Set();
            releaseCallback.Wait(Patience);
        });
        var store = Open(factory, notifier);
        store.Append(Data(1));
        callbackEntered.Wait(Patience).Should().BeTrue("precondition: a delivery is in flight, so disposal must wait for it");

        var disposal = Task.Run(store.Dispose);
        // The single-event path re-checks the same closing flag under the gate; the first append it refuses marks the
        // moment disposal has begun closing (appends that land before that are ordinary, committed appends).
        SpinWait.SpinUntil(() => RefusesAsClosing(store), Patience).Should().BeTrue("precondition: disposal has begun closing");

        var batch = () => store.Append([Data(99)]);

        batch.Should().Throw<ObjectDisposedException>();
        releaseCallback.Set();
        await disposal;
        using var reopened = Open(factory);
        reopened.ReadFrom(0).Should().NotContain(e => e.Payload == """{"n":99}""", "nothing may commit once closing began");
    }

    [Fact]
    public void AppendAsync_with_a_null_event_and_an_expected_version_throws_at_the_call_site()
    {
        using var path = new TempDbPath();
        using var store = Open(Factory(path.DbFile));

        Action act = () => _ = store.AppendAsync(null!, expectedStreamVersion: 0);

        act.Should().Throw<ArgumentNullException>("a usage error must not be deferred into the returned task")
            .Which.ParamName.Should().Be("data");
    }

    [Fact]
    public void AppendAsync_with_a_negative_expected_version_throws_at_the_call_site()
    {
        using var path = new TempDbPath();
        using var store = Open(Factory(path.DbFile));

        Action act = () => _ = store.AppendAsync(Data(1), expectedStreamVersion: -1);

        act.Should().Throw<ArgumentOutOfRangeException>("a usage error must not be deferred into the returned task")
            .Which.ParamName.Should().Be("expectedStreamVersion");
    }

    [Fact]
    public void AppendAsync_with_a_null_batch_throws_at_the_call_site()
    {
        using var path = new TempDbPath();
        using var store = Open(Factory(path.DbFile));

        Action act = () => _ = store.AppendAsync((IReadOnlyList<EventData>)null!);

        act.Should().Throw<ArgumentNullException>("a usage error must not be deferred into the returned task")
            .Which.ParamName.Should().Be("batch");
    }

    [Fact]
    public async Task AppendAsync_runs_the_blocking_write_on_a_dedicated_thread_not_a_thread_pool_thread()
    {
        // ADR-0073: SQLite has no async I/O, so the blocking commit/fsync runs on a dedicated (LongRunning) thread — a
        // burst of per-operation appends must not tie up thread-pool threads. The store notifies synchronously on the
        // thread that ran the append, which is where this observes it.
        using var path = new TempDbPath();
        var onPool = new ConcurrentQueue<bool>();
        using var store = Open(Factory(path.DbFile), new RecordingNotifier(_ => onPool.Enqueue(Thread.CurrentThread.IsThreadPoolThread)));

        await store.AppendAsync(Data(1));
        await store.AppendAsync([Data(2), Data(3)]);

        onPool.Should().Equal(false, false);
    }

    [Fact]
    public void An_append_whose_sequence_prediction_diverges_fails_loud_and_writes_nothing()
    {
        // The chain hash covers the sequence, so it is computed from the sequence the store PREDICTS before the INSERT.
        // An out-of-band edit that lowers AUTOINCREMENT's high-water mark makes SQLite assign a different one; the row
        // would then carry a hash for the wrong sequence, so the append must refuse rather than commit it.
        using var path = new TempDbPath();
        var factory = Factory(path.DbFile);
        using var store = Open(factory);
        store.Append(Data(1));
        store.Append(Data(2));
        store.Append(Data(3));
        SqliteRaw.Exec(factory, "UPDATE sqlite_sequence SET seq = 1 WHERE name = 'events';");

        var act = () => store.Append(Data(4));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("Sequence prediction diverged: chained as 2 but SQLite assigned 4. The chain row is invalid; failing loudly.");
        store.ReadFrom(0).Select(e => e.Sequence).Should().Equal(1L, 2L, 3L);
    }

    [Fact]
    public void An_event_id_collision_in_a_batch_is_not_reported_as_an_idempotency_key_conflict()
    {
        // An id-generator collision is a genuine fault, never a dedup signal (ADR-0066): only a UNIQUE violation on the
        // idempotency-key index is translated into the batch idempotency message.
        using var path = new TempDbPath();
        using var store = Open(Factory(path.DbFile), ids: new FixedIdGenerator("evt-same"));
        store.Append(Data(1));

        var act = () => store.Append([Data(2)]);

        // SQLITE_CONSTRAINT_UNIQUE (19 | 8 << 8): the extended result code for a UNIQUE index violation.
        const int sqliteConstraintUnique = 2067;
        var thrown = act.Should().Throw<Microsoft.Data.Sqlite.SqliteException>().Which;
        thrown.SqliteExtendedErrorCode.Should().Be(sqliteConstraintUnique);
        thrown.Message.Should().Contain("events.id").And.NotContain("idempotency key");
        store.LastSequence.Should().Be(1, "the colliding batch rolled back whole");
    }

    private static bool RefusesAsClosing(SqliteEventStore store)
    {
        try
        {
            store.Append(Data(0, "probe"));
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    private sealed class RecordingNotifier(Action<long> onHead) : IEventNotifier
    {
        public void NotifyAppended(long headSequence) => onHead(headSequence);

        public IDisposable Subscribe(Action<long> onAdvanced) => NoopDisposable.Instance;
    }

    private sealed class FixedIdGenerator(string id) : IIdGenerator
    {
        public string NewId() => id;
    }
}
