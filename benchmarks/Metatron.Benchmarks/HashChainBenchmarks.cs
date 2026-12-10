using System.Security.Cryptography;
using System.Text;
using BenchmarkDotNet.Attributes;
using Metatron;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;

namespace Metatron.Benchmarks;

/// <summary>
/// HASH-CHAIN — CPU-bound (ADR-0017). Two things, both hardware-transferable:
/// <list type="bullet">
/// <item>Per-frame chain compute: keyed (HMAC-SHA256) vs unkeyed (SHA-256). Baseline = unkeyed. This is the
/// marginal CPU each append spends on tamper-evidence; the ratio shows the HMAC surcharge over a bare SHA-256.</item>
/// <item><see cref="SqliteEventStore.VerifyIntegrity()"/>: a full-log walk that recomputes every row's hash
/// and constant-time-compares it (plus the head-anchor check). This is an I/O+CPU read over the whole log;
/// it is reported separately from the pure compute and carries a disk caveat in the doc.</item>
/// </list>
/// </summary>
[MemoryDiagnoser]
[Config(typeof(BenchConfig))]
[BenchmarkCategory("HashChain")]
public class HashChainBenchmarks
{
    private byte[] _key = null!;
    private byte[] _previous = null!;
    private ChainFrame _frame = null!;

    [GlobalSetup]
    public void GlobalSetup()
    {
        _key = RandomNumberGenerator.GetBytes(ChainHash.Length);
        _previous = ChainHash.Genesis;
        // A representative stored frame (~256-byte payload as stored bytes) — the same input the writer hashes.
        _frame = new ChainFrame
        {
            Id = "evt-0000000001",
            Sequence = 1,
            OccurredAtText = DateTimeOffset.UnixEpoch.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            StreamId = "acct",
            Kind = "bench.recorded.v1",
            PayloadCodec = 0,
            StoredPayload = Encoding.UTF8.GetBytes(Payloads.Json(256)),
            SchemaVersion = 1,
        };
    }

    /// <summary>Baseline: one UNKEYED (SHA-256) per-frame chain hash.</summary>
    [Benchmark(Baseline = true)]
    public byte[] ComputeUnkeyed() => ChainHash.Compute(key: null, _previous, _frame);

    /// <summary>One KEYED (HMAC-SHA256) per-frame chain hash — the recommended posture, unforgeable by anyone without the key.</summary>
    [Benchmark]
    public byte[] ComputeKeyed() => ChainHash.Compute(_key, _previous, _frame);
}

/// <summary>
/// VERIFY INTEGRITY at scale — a full tamper-evident chain walk over a pre-populated log (ADR-0017/0025),
/// parametrized by event count. O(N) read + recompute; reported with an explicit disk caveat (it touches
/// the whole log). One store per N is built in <see cref="GlobalSetup"/> with the KEYED chain (the
/// recommended posture, and the more expensive one to verify).
/// </summary>
[MemoryDiagnoser]
[Config(typeof(BenchConfig))]
[BenchmarkCategory("HashChain")]
public class VerifyIntegrityBenchmarks
{
    /// <summary>Log sizes for the whole-log verification walk.</summary>
    [Params(10_000, 100_000)]
    public int N { get; set; }

    private SqliteEventStore _store = null!;
    private string _dbPath = null!;
    private string _keyDir = null!;

    [GlobalSetup]
    public void GlobalSetup()
    {
        _dbPath = TempDb.NewPath("verify-" + N.ToString(System.Globalization.CultureInfo.InvariantCulture));
        _keyDir = _dbPath + ".keys";
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = _dbPath,
            Password = Payloads.Password,
            Pooling = false,
            // SETUP ONLY: OFF keeps building N rows fast. VerifyIntegrity (the measured op) is a read — it never fsyncs.
            Synchronous = SqliteSynchronous.Off,
        });
        _store = new SqliteEventStore(
            factory,
            new ManualClock(DateTimeOffset.UnixEpoch),
            new MonotonicIdGenerator(),
            chainKeyProvider: new UnprotectedFileKeyProvider(_keyDir));

        var payload = Payloads.SmallJson(1);
        for (var i = 0; i < N; i++)
            _store.Append(Payloads.Event("acct", payload));
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        _store.Dispose();
        TempDb.Delete(_dbPath);
        TempDb.DeleteDirectory(_keyDir);
    }

    /// <summary>Walk and verify the entire keyed chain (+ head anchor) over all N events.</summary>
    [Benchmark]
    public bool VerifyIntegrityFullLog() => _store.VerifyIntegrity().IsValid;
}
