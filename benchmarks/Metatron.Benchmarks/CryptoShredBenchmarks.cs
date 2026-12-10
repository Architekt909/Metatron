using BenchmarkDotNet.Attributes;
using Metatron;
using Metatron.Sqlite;
using Metatron.Testing;

namespace Metatron.Benchmarks;

/// <summary>
/// CRYPTO-SHRED READ COST — mixed (ADR-0018). Compares reading a stream whose key was SHREDDED (the
/// placeholder/tombstone path — the data key is gone, so the read short-circuits to the defined shredded
/// marker without AES-GCM decryption) against a NORMAL decrypt-read of an equivalent live-key stream
/// (per-stream data key unwrap + AES-GCM decrypt per row). Baseline = the normal decrypt-read. The point is
/// that a shredded read is not MORE expensive than a normal read — forgetting data is cheap on the read path,
/// because the tombstone is detected before any decryption. Both stores have payload encryption on; the
/// read is a small bounded page so the per-row crypto cost dominates the fixed query overhead.
/// </summary>
[MemoryDiagnoser]
[Config(typeof(BenchConfig))]
[BenchmarkCategory("CryptoShred")]
public class CryptoShredBenchmarks
{
    private const int RowsPerStream = 1_000;
    private const string LiveStream = "live-scope";
    private const string ShreddedStream = "shredded-scope";

    private SqliteEventStore _store = null!;
    private string _dbPath = null!;
    private string _keyDir = null!;

    [GlobalSetup]
    public void GlobalSetup()
    {
        _dbPath = TempDb.NewPath("shred");
        _keyDir = _dbPath + ".keys";
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = _dbPath,
            Password = Payloads.Password,
            Pooling = false,
            Synchronous = SqliteSynchronous.Off, // setup-only; reads (the measured op) never fsync.
        });
        // payloadKeyProvider ON ⇒ every payload AES-GCM-encrypted under a per-stream data key (ADR-0018).
        _store = new SqliteEventStore(
            factory,
            new ManualClock(DateTimeOffset.UnixEpoch),
            new MonotonicIdGenerator(),
            payloadKeyProvider: new UnprotectedFileKeyProvider(_keyDir));

        var payload = Payloads.Json(256);
        for (var i = 0; i < RowsPerStream; i++)
        {
            _store.Append(Payloads.Event(LiveStream, payload));
            _store.Append(Payloads.Event(ShreddedStream, payload));
        }

        // Destroy the shredded stream's data key: its rows now read back as ShreddedPayload.Json with no
        // decryption (the read path detects the tombstone before AES-GCM).
        _store.Maintenance.ShredStreamKey(ShreddedStream);
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        _store.Dispose();
        TempDb.Delete(_dbPath);
        TempDb.DeleteDirectory(_keyDir);
    }

    /// <summary>Baseline: a NORMAL decrypt-read — read a live-key stream, AES-GCM-decrypting each row's payload.</summary>
    [Benchmark(Baseline = true)]
    public int NormalDecryptRead() => _store.ReadStream(LiveStream).Count;

    /// <summary>Read the SHREDDED stream — the tombstone path returns the placeholder marker, no decryption.</summary>
    [Benchmark]
    public int ShreddedRead() => _store.ReadStream(ShreddedStream).Count;
}
