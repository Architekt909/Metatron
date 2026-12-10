using System.Diagnostics.CodeAnalysis;
using BenchmarkDotNet.Attributes;
using Metatron.Serialization;

namespace Metatron.Benchmarks;

/// <summary>
/// SERIALIZATION — CPU-bound, pure (no I/O). Measures the stable-<c>kind</c> JSON envelope path
/// (<see cref="EventSerializer"/>, ADR-0002): serialize a typed event to its payload JSON, deserialize a
/// payload back to the typed event (registry-keyed), and the round-trip. Baseline is serialize. These ns/op
/// numbers + ratios are CPU-bound and transfer across machines (no disk, no fsync). The serializer reflects
/// over consumer event types at runtime (the documented trim/AOT seam), so the benchmark carries the same
/// <c>[RequiresUnreferencedCode]</c>/<c>[RequiresDynamicCode]</c> suppression the API documents — a benchmark
/// is not a trimmed app, and the warning is informational here.
/// </summary>
[MemoryDiagnoser]
[Config(typeof(BenchConfig))]
[BenchmarkCategory("Serialization")]
[SuppressMessage("AOT", "IL2026:RequiresUnreferencedCode",
    Justification = "The benchmark intentionally exercises the reflection-based payload path the API documents; the harness is never trimmed/AOT-published.")]
[SuppressMessage("AOT", "IL3050:RequiresDynamicCode",
    Justification = "Same as IL2026: a JIT benchmark host, never an AOT consumer.")]
public class SerializationBenchmarks
{
    /// <summary>A representative consumer event payload (the opaque shape a real consumer registers).</summary>
    public sealed record MetricSampled(string Host, long Sequence, double Value, string Note) : IEvent;

    private const string Kind = "bench.metric.sampled.v1";

    private EventSerializer _serializer = null!;
    private MetricSampled _event = null!;
    private string _payloadJson = null!;

    [GlobalSetup]
    public void GlobalSetup()
    {
        var registry = new EventKindRegistry().Register<MetricSampled>(Kind);
        _serializer = new EventSerializer(registry);
        _event = new MetricSampled("bench-host-01", 12_345, 42.5, "a representative note field on a sampled metric event");
        // Capture the serialized form once so the deserialize/round-trip benchmarks have a stable input.
        _payloadJson = _serializer.SerializePayload(_event);
    }

    /// <summary>Baseline: serialize a typed event to its JSON payload (no kind wrapper).</summary>
    [Benchmark(Baseline = true)]
    public string Serialize() => _serializer.SerializePayload(_event);

    /// <summary>Deserialize a payload back to the typed event via the kind registry.</summary>
    [Benchmark]
    public IEvent Deserialize() => _serializer.DeserializePayload(Kind, _payloadJson);

    /// <summary>Full round-trip: serialize then deserialize — the cost of one event crossing the boundary both ways.</summary>
    [Benchmark]
    public IEvent RoundTrip() => _serializer.DeserializePayload(Kind, _serializer.SerializePayload(_event));
}
