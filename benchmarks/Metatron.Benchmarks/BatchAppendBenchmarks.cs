using BenchmarkDotNet.Attributes;
using Metatron;
using Metatron.Sqlite;
using Metatron.Testing;

namespace Metatron.Benchmarks;

/// <summary>
/// BATCH APPEND throughput (Metatron ADR-0056). The append path is fsync/disk-DOMINATED (synchronous=FULL),
/// so the win of <c>Append(IReadOnlyList&lt;EventData&gt;)</c> is amortizing ONE transaction + ONE fsync over a
/// whole batch instead of paying per event. Both benchmarks write the SAME <see cref="BatchSize"/> events to a
/// real encrypted WAL store, so comparing their per-invocation time (the BenchmarkDotNet Ratio against the
/// one-by-one baseline) is the throughput multiplier directly.
/// <para>No throughput number is published anywhere until MEASURED on the target hardware (ADR-0056's
/// claims-audit gate): this is the harness that produces it; the figure is never hard-coded into docs.</para>
/// </summary>
[MemoryDiagnoser]
[Config(typeof(BenchConfig))]
[BenchmarkCategory("Append")]
public class BatchAppendBenchmarks
{
    /// <summary>The number of events written per invocation, by both the batch and one-by-one paths.</summary>
    [Params(10, 100)]
    public int BatchSize { get; set; }

    private SqliteEventStore _store = null!;
    private string _path = null!;
    private EventData[] _batch = null!;

    [GlobalSetup]
    public void GlobalSetup()
    {
        _path = TempDb.NewPath("batch-append");
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = _path,
            Password = Payloads.Password,
            Pooling = false,
        });
        // Deterministic clock/id doubles keep id/time stamping out of the measurement's variance — we are
        // timing the durable write and its fsync amortization, not Guid/clock syscalls.
        _store = new SqliteEventStore(factory, new ManualClock(DateTimeOffset.UnixEpoch), new MonotonicIdGenerator());

        // A ~512-byte payload, representative of a real event and above the compression threshold.
        var payload = Payloads.Json(512);
        _batch = [.. Enumerable.Range(0, BatchSize).Select(_ => Payloads.Event("s", payload))];
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        _store.Dispose();
        TempDb.Delete(_path);
    }

    /// <summary>BASELINE: the same events appended one by one — one transaction + one fsync PER event.</summary>
    [Benchmark(Baseline = true)]
    public void AppendOneByOne()
    {
        foreach (var data in _batch)
            _store.Append(data);
    }

    /// <summary>ATOMIC BATCH (ADR-0056): all <see cref="BatchSize"/> events in ONE transaction + ONE fsync.</summary>
    [Benchmark]
    public IReadOnlyList<EventEnvelope> AppendBatch() => _store.Append(_batch);
}
