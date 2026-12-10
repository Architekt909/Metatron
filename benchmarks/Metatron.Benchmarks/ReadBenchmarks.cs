using BenchmarkDotNet.Attributes;
using Metatron;
using Metatron.Sqlite;
using Metatron.Testing;

namespace Metatron.Benchmarks;

/// <summary>
/// READ — mixed (WAL reader on per-operation connections; index-served). One store is pre-populated once in
/// <see cref="GlobalSetup"/> with a fixed corpus spread across several streams; the variants then exercise
/// the four read shapes the port offers. Baseline is a bounded forward page (the cheap, common cursor read);
/// the unbounded full scan, the bounded tail, and a per-stream read are measured against it. A bounded page
/// and a tail read are O(page) regardless of log size (they stop after N index rows); the full scan is O(N),
/// which is the point of the Ratio.
/// </summary>
[MemoryDiagnoser]
[Config(typeof(BenchConfig))]
[BenchmarkCategory("Read")]
public class ReadBenchmarks
{
    private const int TotalEvents = 50_000;
    private const int StreamCount = 50;
    private const int PageSize = 1_000;

    private SqliteEventStore _store = null!;
    private string _dbPath = null!;
    private string _midStream = null!;

    [GlobalSetup]
    public void GlobalSetup()
    {
        _dbPath = TempDb.NewPath("read");
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = _dbPath,
            Password = Payloads.Password,
            Pooling = false,
        });
        _store = new SqliteEventStore(factory, new ManualClock(DateTimeOffset.UnixEpoch), new MonotonicIdGenerator());

        var payload = Payloads.Json(256);
        for (var i = 0; i < TotalEvents; i++)
        {
            // Round-robin across StreamCount streams so a per-stream read returns ~TotalEvents/StreamCount rows.
            var stream = "stream-" + (i % StreamCount).ToString(System.Globalization.CultureInfo.InvariantCulture);
            _store.Append(Payloads.Event(stream, payload));
        }

        _midStream = "stream-" + (StreamCount / 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        _store.Dispose();
        TempDb.Delete(_dbPath);
    }

    /// <summary>Baseline: a bounded forward page from a cursor (ADR-0005) — the common catch-up read shape.</summary>
    [Benchmark(Baseline = true)]
    public int ReadFromBoundedPage() => _store.ReadFrom(afterSequence: 0, limit: PageSize).Count;

    /// <summary>Unbounded full scan: read the entire log in order — O(N), the cold-replay input.</summary>
    [Benchmark]
    public int ReadFromFullScan() => _store.ReadFrom().Count;

    /// <summary>Bounded tail read: the newest <c>PageSize</c> events (ADR-0005) — index-walked, not scan-and-take.</summary>
    [Benchmark]
    public int ReadLatestPage() => _store.ReadLatest(PageSize).Count;

    /// <summary>Per-stream read: all events in one stream (ADR-0005) — served by the (stream_id, sequence) index.</summary>
    [Benchmark]
    public int ReadStreamOneStream() => _store.ReadStream(_midStream).Count;
}
