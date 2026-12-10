using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using Metatron;
using Metatron.Projections;
using Metatron.Snapshots;
using Metatron.Sqlite;
using Metatron.Testing;

namespace Metatron.Benchmarks;

/// <summary>
/// A deliberately CHEAP job for the at-scale replay tier (docs/benchmarks.md §3): 1 warmup + 3 measured
/// iterations, 1 launch. The 1,000,000-event tier folds a million rows PER OP, so a normal iteration count
/// would run for many minutes with no extra insight — the GOAL here is the scaling SHAPE (cold ≈ O(N) vs
/// snapshot-accelerated ≈ flat), not a tight absolute. Three iterations still yield a mean + spread.
/// </summary>
internal sealed class ReplayScaleConfig : ManualConfig
{
    public ReplayScaleConfig()
    {
        AddJob(Job.Default
            .WithWarmupCount(1)
            .WithIterationCount(3)
            .WithLaunchCount(1)
            .WithId("ReplayScale"));
        WithOptions(ConfigOptions.Default);
    }
}

/// <summary>
/// REPLAY AT SCALE — CPU + I/O. The headline scaling-shape comparison (docs/benchmarks.md §3): a COLD full
/// fold (read every row, fold it) versus a SNAPSHOT-ACCELERATED startup (restore a blob, fold only the tail)
/// at N ∈ {10k, 100k, 1M} via <c>[Params]</c>. Cold replay is O(N) — its time should grow ~linearly with N;
/// snapshot-accelerated startup should be ~FLAT across N because it restores state at the head watermark and
/// folds an empty (or tiny) tail. That divergence — a rising line vs a flat one — is the proof that snapshots
/// bound startup cost on a large log, and it is hardware-INDEPENDENT (the shape transfers; the ms do not).
/// <para>Setup-only durability note: the corpus is BUILT with <c>synchronous=OFF</c> so populating up to a
/// million rows is tractable. This affects ONLY the (unmeasured) setup writes; the MEASURED operations are
/// reads/folds, which never fsync, so the durability posture is irrelevant to the numbers reported here.</para>
/// </summary>
[MemoryDiagnoser]
[Config(typeof(ReplayScaleConfig))]
[BenchmarkCategory("ReplayScale")]
public class ReplayScaleBenchmarks
{
    /// <summary>Event-count tiers. The 1M tier is kept cheap by the dedicated low-iteration config above.</summary>
    [Params(10_000, 100_000, 1_000_000)]
    public int N { get; set; }

    private SqliteEventStore _store = null!;
    private InMemorySnapshotStore _snapshots = null!;
    private Replayer _replayer = null!;
    private string _dbPath = null!;

    [GlobalSetup]
    public void GlobalSetup()
    {
        _dbPath = TempDb.NewPath("replay-" + N.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = _dbPath,
            Password = Payloads.Password,
            Pooling = false,
            // SETUP ONLY (see class remarks): OFF makes building N rows fast. Reads — the measured op — never fsync.
            Synchronous = SqliteSynchronous.Off,
        });
        _store = new SqliteEventStore(factory, new ManualClock(DateTimeOffset.UnixEpoch), new MonotonicIdGenerator());
        _replayer = new Replayer(_store);

        var payload = Payloads.SmallJson(1);
        for (var i = 0; i < N; i++)
            _store.Append(Payloads.Event("acct", payload));

        // A snapshot taken AT THE HEAD: snapshot-accelerated startup then restores this blob and folds an
        // empty tail — exactly the "skip the prefix" win. Stored in-memory so the snapshot lookup itself adds
        // no disk read to the measured path (we are isolating fold cost vs restore cost).
        var head = new CountingProjection();
        _replayer.Rebuild(head);
        _snapshots = new InMemorySnapshotStore();
        _snapshots.Save(new Snapshot
        {
            ProjectionName = head.Name,
            ThroughSequence = head.Position,
            State = head.CaptureState(),
            CreatedAt = DateTimeOffset.UnixEpoch,
        });
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        _store.Dispose();
        TempDb.Delete(_dbPath);
    }

    /// <summary>
    /// COLD full fold: rebuild a projection from sequence 0, reading and folding every one of the N events.
    /// O(N) — the line whose slope the doc reports.
    /// </summary>
    [Benchmark(Baseline = true)]
    public long ColdReplayFullFold()
    {
        var projection = new CountingProjection();
        _replayer.Rebuild(projection);
        return projection.Position;
    }

    /// <summary>
    /// SNAPSHOT-ACCELERATED startup: restore the head snapshot and fold only the tail after its watermark
    /// (here: nothing). ~Flat across N — the win the doc reports as a near-horizontal line.
    /// </summary>
    [Benchmark]
    public long SnapshotReplayStartup()
    {
        var projection = new CountingProjection();
        _replayer.RebuildFromSnapshot(projection, _snapshots);
        return projection.Position;
    }
}
