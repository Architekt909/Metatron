using Metatron.Projections;
using Metatron.Snapshots;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The ADR-0012 thread-safety contract, proven over a real database file: concurrent appends with no
/// external lock are never lost or torn (unique, contiguous sequences); two store instances on one file keep
/// one valid chain on every append path; readers running during writes always observe a consistent committed
/// prefix; the snapshot/checkpoint stores and the maintenance door stay safe alongside appends; and a
/// <c>:memory:</c> store keeps reads on the writer's database. Every assertion is an invariant over joined
/// workers; where a test needs a read to overlap the writes, the writer pauses once until that read has happened,
/// so the overlap is guaranteed rather than left to timing.
/// </summary>
public sealed class SqliteConcurrencyTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    // How long a paused writer waits for the reader it is waiting on before failing the test: generous, because it
    // bounds only a failure (a reader that never runs), never a passing run.
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(30);

    private static EventData Data(string stream, int i) => new()
    {
        StreamId = stream,
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{i}}}""",
        SchemaVersion = 1,
    };

    // A store on the given file, opened with synchronous = NORMAL. These tests are about the write lock, the store's
    // gate and WAL snapshot visibility, none of which depends on when SQLite fsyncs; synchronous only decides that
    // (DurabilityTests pins the FULL default), so NORMAL gives the same interleavings without a flush per commit.
    private static SqliteEventStore Open(string dbFile, string idPrefix = "evt-", IKeyProvider? chainKey = null) => new(
        new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = dbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            JournalMode = SqliteJournalMode.Wal,
            Synchronous = SqliteSynchronous.Normal,
        }),
        new ManualClock(Origin), new MonotonicIdGenerator(idPrefix), chainKeyProvider: chainKey);

    [Fact]
    [Trait("Category", "Release")] // 58 s on the Mac, suite of 2026-11-09
    public void Concurrent_appends_without_an_external_lock_are_complete_and_contiguously_sequenced()
    {
        const int writers = 4;
        const int perWriter = 50;
        const int total = writers * perWriter;

        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());

        Soak.RunWorkers(writers, w =>
        {
            for (var i = 0; i < perWriter; i++)
                temp.Store.Append(Data("s" + w, i));
        });

        var events = temp.Store.ReadFrom(0);
        events.Select(e => e.Sequence).Should().Equal(Enumerable.Range(1, total).Select(i => (long)i), "no append may be lost");
        events.Select(e => e.Id).Should().OnlyHaveUniqueItems();
        for (var w = 0; w < writers; w++)
        {
            var stream = "s" + w;
            events.Where(e => e.StreamId == stream).Select(e => e.Payload)
                .Should().Equal(Enumerable.Range(0, perWriter).Select(i => Data(stream, i).Payload), "each writer's appends land whole and in its order");
        }
    }

    [Theory]
    [InlineData("single")]
    [InlineData("batch")]
    [InlineData("async")]
    [Trait("Category", "Release")] // 43 s on the Mac, suite of 2026-11-09
    public void Two_store_instances_on_one_file_append_concurrently_and_keep_a_valid_chain(string appendPath)
    {
        // The in-process proxy for two processes writing one database (the cross-process proof is
        // CrossProcessChainTests): two instances on one file have SEPARATE in-process write gates, so their appends
        // serialize only through SQLite's write lock. Each row's predecessor is read from the COMMITTED head under
        // BEGIN IMMEDIATE, never from state kept by the calling instance, so neither can chain off a stale head and
        // fork the single global chain. The batch path threads the predecessor across its run and the async path runs
        // the same code on a dedicated thread, so each append path gets the same proof. Multi-writer is a SUPPORTED
        // capability, not something to refuse with a guard.
        using var db = new TempDbPath();
        var keys = new InMemoryKeyProvider(); // a SHARED chain key so both instances compute the same HMAC chain
        const int batches = 20;
        const int batchSize = 5;
        const int perInstance = batches * batchSize;

        using (var a = Open(db.DbFile, "a-", keys))
        using (var b = Open(db.DbFile, "b-", keys))
        {
            Soak.RunWorkers(2, w =>
            {
                var store = w == 0 ? a : b;
                var stream = w == 0 ? "sa" : "sb";
                for (var i = 0; i < batches; i++)
                {
                    var batch = Enumerable.Range(i * batchSize, batchSize).Select(n => Data(stream, n)).ToList();
                    switch (appendPath)
                    {
                        case "single":
                            foreach (var e in batch)
                                store.Append(e);
                            break;
                        case "batch":
                            store.Append(batch);
                            break;
                        case "async":
                            foreach (var e in batch)
                                store.AppendAsync(e).GetAwaiter().GetResult();
                            break;
                        default:
                            throw new ArgumentOutOfRangeException(nameof(appendPath), appendPath, "Unknown append path.");
                    }
                }
            });
        }

        // Re-open a fresh instance and walk the whole chain: it must verify and carry every event from both
        // instances, contiguously sequenced — a forked chain would fail VerifyIntegrity or lose events.
        using var verifier = Open(db.DbFile, "v-", keys);
        var report = verifier.VerifyIntegrity();
        report.IsValid.Should().BeTrue($"two instances on one file keep the single global chain intact (failure: {report.Failure})");
        verifier.VerifyHead().IsIntact.Should().BeTrue();
        var events = verifier.ReadFrom(0);
        events.Select(e => e.Sequence).Should().Equal(Enumerable.Range(1, 2 * perInstance).Select(i => (long)i));
        events.Select(e => e.Id).Should().OnlyHaveUniqueItems();
        foreach (var stream in new[] { "sa", "sb" })
        {
            events.Where(e => e.StreamId == stream).Select(e => e.Payload)
                .Should().Equal(Enumerable.Range(0, perInstance).Select(n => Data(stream, n).Payload), "every append from both instances landed, in order");
        }
    }

    [Fact]
    public void Maintenance_rechain_serializes_with_a_concurrent_writer_on_another_connection()
    {
        // Contract guard for sanctioned maintenance — RewritePayload / RechainLog / TruncateBelow read the
        // committed rows, then rewrite every chain hash and re-anchor the head in ONE transaction, so they MUST
        // take SQLite's write lock UP FRONT (BEGIN IMMEDIATE / deferred:false), exactly like Append. A DEFERRED
        // begin would pin a read snapshot first; once a writer on ANOTHER connection commits under that snapshot,
        // the re-chain's first UPDATE cannot upgrade and fails ("database is locked" / SQLITE_BUSY_SNAPSHOT).
        // Microsoft.Data.Sqlite's bare BeginTransaction() is already non-deferred; the maintenance calls say
        // deferred:false explicitly so a change of that default cannot make them deferred, and this test fails if
        // they ever are. Two store instances on one file have SEPARATE write gates, so they serialize only via
        // SQLite — the in-process equivalent of the cross-process case. The AfterReChainReadForTests seam fires in
        // exactly the read→write window, so the race is reproduced deterministically.
        using var db = new TempDbPath();
        var keys = new InMemoryKeyProvider(); // a SHARED chain key so both instances compute the same HMAC chain

        using var maintenance = Open(db.DbFile, "m-", keys);

        // The appender gives up fast under contention: busy_timeout 0 turns off SQLite's own wait, and a 1 s
        // DefaultTimeout caps Microsoft.Data.Sqlite's managed retry of SQLITE_BUSY (30 s by default). A test knob only.
        using var appender = new SqliteEventStore(
            new SqliteConnectionFactory(new SqliteDatabaseOptions
            {
                DataSource = db.DbFile,
                Pooling = false,
                AllowUnencryptedAtRest = true,
                Synchronous = SqliteSynchronous.Normal,
                BusyTimeoutMs = 0,
                OnConnectionOpened = connection => connection.DefaultTimeout = 1,
            }),
            new ManualClock(Origin), new MonotonicIdGenerator("a-"), chainKeyProvider: keys);

        for (var i = 0; i < 5; i++)
            maintenance.Append(Data("seed", i)); // a handful of rows to re-chain

        // Probe the lock from the OTHER connection inside the re-chain's read→write window:
        //   IMMEDIATE: maintenance HOLDS the write lock, so the probe append is refused as busy — positive proof.
        //   DEFERRED:  maintenance holds NO write lock, so the probe commits at once (failing this assertion), and the
        //              re-chain's write upgrade would then fail SQLITE_BUSY_SNAPSHOT.
        maintenance.AfterReChainReadForTests = () =>
        {
            maintenance.AfterReChainReadForTests = null; // one-shot — never re-enter on a later re-chain
            var probe = () => appender.Append(Data("concurrent", 99));
            probe.Should().Throw<StoreBusyException>(
                "sanctioned maintenance must hold SQLite's write lock from BEGIN (IMMEDIATE), so a writer on another "
                + "connection waits for it instead of committing under the re-chain's read snapshot");
        };

        var rechain = maintenance.Maintenance.RechainLog;
        rechain.Should().NotThrow();

        // With the re-chain committed and the lock released, the other connection's append goes straight through.
        appender.Append(Data("concurrent", 99));

        // The single global chain stayed valid and carries the seed plus the one concurrent append.
        using var verifier = Open(db.DbFile, "v-", keys);
        verifier.VerifyIntegrity().IsValid.Should().BeTrue("re-chaining under a concurrent writer kept the chain intact");
        verifier.ReadFrom(0).Select(e => e.Payload)
            .Should().Equal([.. Enumerable.Range(0, 5).Select(i => Data("seed", i).Payload), Data("concurrent", 99).Payload]);
    }

    [Fact]
    public void Append_returns_the_sequence_the_row_actually_received()
    {
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());

        var returned = Enumerable.Range(0, 10).Select(i => temp.Store.Append(Data("s", i))).ToList();

        // RETURNING correctness: the envelope handed back must be exactly the stored row.
        returned.Should().BeEquivalentTo(temp.Store.ReadFrom(0), o => o.WithStrictOrdering());
    }

    [Fact]
    [Trait("Category", "Release")] // 23 s on the Mac, suite of 2026-11-09
    public async Task Readers_during_writes_always_see_a_consistent_committed_prefix()
    {
        const int total = 150;
        using var path = new TempDbPath();
        using var store = Open(path.DbFile);
        using var partialPrefixSeen = new ManualResetEventSlim();

        // Halfway through, the writer waits until the reader has seen a partly written log, so at least one read
        // overlaps the writes however the threads are scheduled.
        var writer = Task.Run(() =>
        {
            for (var i = 0; i < total; i++)
            {
                if (i == total / 2 && !partialPrefixSeen.Wait(HandshakeTimeout))
                    throw new TimeoutException("The reader never observed the partly written log.");
                store.Append(Data("s", i));
            }
        });

        // Read continuously while the writer runs. Every observation must be a clean prefix: sequences
        // exactly 1..count with no gaps, holes, or torn rows — WAL snapshot isolation per read.
        var partialObservations = 0;
        while (!writer.IsCompleted)
        {
            var snapshot = store.ReadFrom(0);
            snapshot.Select(e => e.Sequence)
                .Should().Equal(Enumerable.Range(1, snapshot.Count).Select(i => (long)i));
            if (snapshot.Count is > 0 and < total)
            {
                partialObservations++;
                partialPrefixSeen.Set();
            }
        }

        await writer; // surfaces a writer failure with its own message
        partialObservations.Should().BePositive("at least one read ran while the log was partly written");
        store.ReadFrom(0).Select(e => e.Payload)
            .Should().Equal(Enumerable.Range(0, total).Select(i => Data("s", i).Payload), "the final read sees everything committed");
    }

    [Fact]
    [Trait("Category", "Release")] // 12 s on the Mac, suite of 2026-11-09
    public void Snapshot_checkpoint_and_maintenance_traffic_is_safe_alongside_appends()
    {
        const int total = 100;
        const int sidecarRounds = 25;
        using var path = new TempDbPath();
        using var store = Open(path.DbFile);
        var snapshots = new SqliteSnapshotStore(store);
        var checkpoints = new SqliteCheckpointStore(store);

        // Worker 0 appends; worker 1 drives the snapshot and checkpoint stores and the maintenance door on the same
        // database. A worker that throws fails the test after both are joined.
        Soak.RunWorkers(2, w =>
        {
            if (w == 0)
            {
                for (var i = 0; i < total; i++)
                    store.Append(Data("s", i));
                return;
            }

            for (var i = 1; i <= sidecarRounds; i++)
            {
                snapshots.Save(new Snapshot
                {
                    ProjectionName = "p",
                    ThroughSequence = i,
                    State = [1, 2, 3],
                    CreatedAt = Origin,
                });
                _ = snapshots.TryLoadLatest("p");
                checkpoints.SetPosition("p", i);
                _ = checkpoints.GetPosition("p");
                _ = store.Maintenance.GetStorageStats();
            }
        });

        store.ReadFrom(0).Select(e => e.Payload).Should().Equal(Enumerable.Range(0, total).Select(i => Data("s", i).Payload));
        snapshots.TryLoadLatest("p")!.ThroughSequence.Should().Be(sidecarRounds);
        checkpoints.GetPosition("p").Should().Be(sidecarRounds);
    }

    [Fact]
    public void An_in_memory_store_reads_its_own_writes()
    {
        // Each NEW connection to :memory: is a separate empty database — this proves reads are routed to
        // the writer connection (under the gate) instead of opening a fresh empty one (ADR-0012).
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = ":memory:", Pooling = false });
        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());

        store.Append(Data("s", 1));
        store.Append(Data("s", 2));

        store.LastSequence.Should().Be(2);
        store.ReadFrom(0).Select(e => e.Payload).Should().Equal(Data("s", 1).Payload, Data("s", 2).Payload);
        store.ReadLatest(1).Single().Sequence.Should().Be(2);
    }

    [Fact]
    public async Task The_catch_up_pump_chases_a_concurrent_writer_to_a_consistent_head()
    {
        const int total = 120;
        using var path = new TempDbPath();
        using var store = Open(path.DbFile);
        var checkpoints = new SqliteCheckpointStore(store);
        using var partialRunSeen = new ManualResetEventSlim();

        // Halfway through, the writer waits until the pump has stopped short of the final head at least once, so the
        // pump really chases a moving head however the threads are scheduled.
        var writer = Task.Run(() =>
        {
            for (var i = 0; i < total; i++)
            {
                if (i == total / 2 && !partialRunSeen.Wait(HandshakeTimeout))
                    throw new TimeoutException("The pump never ran while the log was partly written.");
                store.Append(Data("s", 1));
            }
        });

        // Pump repeatedly while the writer races ahead; after the writer finishes, one final pump must
        // land the projection exactly at the head with every event folded exactly once.
        var projection = new SummingProjection();
        var pump = new CatchUpPump(store, checkpoints, pageSize: 16);
        var partialRuns = 0;
        while (!writer.IsCompleted)
        {
            if (pump.RunToHead(projection) is > 0 and < total)
            {
                partialRuns++;
                partialRunSeen.Set();
            }
        }

        await writer; // surfaces a writer failure with its own message
        var position = pump.RunToHead(projection);

        partialRuns.Should().BePositive("the pump ran at least once while the writer was still appending");
        position.Should().Be(total);
        projection.AppliedSequences.Should().Equal(Enumerable.Range(1, total).Select(i => (long)i));
        projection.Sum.Should().Be(total);
        checkpoints.GetPosition(projection.Name).Should().Be(total);
    }
}
