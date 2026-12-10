using System.Globalization;
using System.Text;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;
using Metatron;
using Metatron.Sqlite;

namespace Metatron.Benchmarks;

/// <summary>
/// COMPRESSION — CPU-bound (zstd, ADR-0007). Compress + decompress realistic JSON payloads at sizes
/// 256 B / 4 KB / 64 KB via <c>[Params]</c>. The doc (§3) reports BOTH the compression RATIO (encoded ÷
/// original, surfaced by the custom <see cref="CompressionRatioColumn"/>) and THROUGHPUT (derived from the
/// per-call ns and the payload size — bytes ÷ time). These are CPU-bound and transfer across machines.
/// Baseline is compress. ZstdSharp's encode/decode share a process-wide gate inside the codec (it is not
/// thread-safe); the benchmark calls are single-threaded, so the gate adds only an uncontended lock.
/// </summary>
[MemoryDiagnoser]
[Config(typeof(CompressionConfig))]
[BenchmarkCategory("Compression")]
public class CompressionBenchmarks
{
    /// <summary>Payload sizes (approximate UTF-8 bytes). Spans a hot-path event up to a fat document.</summary>
    [Params(256, 4_096, 65_536)]
    public int PayloadBytes { get; set; }

    // The concrete public codec a consumer constructs (and passes as IPayloadCodec to the store). Held as the
    // concrete type so the micro-benchmark measures zstd directly with no interface-dispatch noise (CA1859).
    private ZstdPayloadCodec _codec = null!;
    private byte[] _plaintext = null!;
    private byte[] _compressed = null!;

    /// <summary>Original byte length for the current <see cref="PayloadBytes"/> — read by the ratio column.</summary>
    internal int OriginalLength => _plaintext.Length;

    /// <summary>Compressed byte length for the current <see cref="PayloadBytes"/> — read by the ratio column.</summary>
    internal int CompressedLength => _compressed.Length;

    [GlobalSetup]
    public void GlobalSetup()
    {
        _codec = new ZstdPayloadCodec();
        _plaintext = Encoding.UTF8.GetBytes(Payloads.Json(PayloadBytes));
        _compressed = _codec.Encode(_plaintext);
    }

    /// <summary>Baseline: compress one payload with zstd (level 3, the codec default).</summary>
    [Benchmark(Baseline = true)]
    public byte[] Compress() => _codec.Encode(_plaintext);

    /// <summary>Decompress the pre-compressed payload back to the original bytes.</summary>
    [Benchmark]
    public byte[] Decompress() => _codec.Decode(_compressed);
}

/// <summary>
/// The compression config: the shared short/tuned job plus a <see cref="CompressionRatioColumn"/> so the
/// summary table (and thus docs/benchmarks.md) carries the encoded ÷ original ratio next to the timings.
/// </summary>
internal sealed class CompressionConfig : ManualConfig
{
    public CompressionConfig()
    {
        Add(new BenchConfig());
        AddColumn(new CompressionRatioColumn());
    }
}

/// <summary>
/// A custom BenchmarkDotNet column reporting the zstd compression ratio (encoded ÷ original, lower is
/// better) for the current payload-size parameter. Pure metadata derived from the benchmark's own
/// instance — no extra measurement; it just surfaces the sizes the benchmark already computed in setup.
/// </summary>
internal sealed class CompressionRatioColumn : IColumn
{
    public string Id => nameof(CompressionRatioColumn);

    public string ColumnName => "Ratio(out/in)";

    public string Legend => "zstd compressed size ÷ original size (lower = better compression)";

    public UnitType UnitType => UnitType.Dimensionless;

    public bool AlwaysShow => true;

    public ColumnCategory Category => ColumnCategory.Custom;

    // After the baseline ratio column so the two read left-to-right naturally.
    public int PriorityInCategory => 1;

    public bool IsNumeric => true;

    public bool IsDefault(Summary summary, BenchmarkCase benchmarkCase) => false;

    public bool IsAvailable(Summary summary) => true;

    public string GetValue(Summary summary, BenchmarkCase benchmarkCase) =>
        GetValue(summary, benchmarkCase, SummaryStyle.Default);

    public string GetValue(Summary summary, BenchmarkCase benchmarkCase, SummaryStyle style)
    {
        // Only meaningful for the Compress baseline (decompress has no "ratio"); read the size param and
        // re-derive the ratio from a one-off codec call. Cheap and exact — the same codec the benchmark uses.
        if (!benchmarkCase.Parameters.Items.Any(p => string.Equals(p.Name, nameof(CompressionBenchmarks.PayloadBytes), StringComparison.Ordinal)))
            return "-";

        var bytes = (int)benchmarkCase.Parameters[nameof(CompressionBenchmarks.PayloadBytes)]!;
        var plaintext = Encoding.UTF8.GetBytes(Payloads.Json(bytes));
        var compressed = new ZstdPayloadCodec().Encode(plaintext);
        var ratio = (double)compressed.Length / plaintext.Length;
        return ratio.ToString("F3", CultureInfo.InvariantCulture);
    }
}
