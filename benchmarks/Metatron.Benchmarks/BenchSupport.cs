using System.Globalization;
using System.Text;
using System.Text.Json;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using Metatron;
using Metatron.Projections;
using Metatron.Snapshots;

namespace Metatron.Benchmarks;

// Shared helpers + the tuned BenchmarkDotNet config used by every benchmark in this harness. None of this
// is part of any product surface — it exists only to drive measurement.

/// <summary>
/// A SHORT/TUNED BenchmarkDotNet job (documented in docs/benchmarks.md §1): a modest, fixed warmup +
/// iteration count so the whole suite finishes in a reasonable wall-clock while staying statistically
/// meaningful. Absolutes are therefore indicative; the headline outputs are the RATIOS (Baseline columns)
/// and the SCALING SHAPES, both of which are robust to a short job and transfer across machines. One shared
/// config keeps every category on the same footing and turns MemoryDiagnoser on globally (allocations matter
/// for a kernel). RatioStyle shows value + percentage so the doc can quote "≈1.Nx" directly.
/// </summary>
internal sealed class BenchConfig : ManualConfig
{
    public BenchConfig()
    {
        // A single tuned job: 3 warmup + 6 measured iterations, 1 launch. Enough to stabilize the mean and
        // emit a real standard deviation/error, far short of the default (~15+ iterations × multiple launches)
        // that would push the at-scale replay tier into many minutes. The I/O-bound append/read tiers are
        // disk-bound, so more iterations would not tighten them meaningfully — the variance is the disk's.
        var job = Job.Default
            .WithWarmupCount(3)
            .WithIterationCount(6)
            .WithLaunchCount(1)
            .WithId("ShortTuned");

        AddJob(job);
        // Inherit columns/exporters/loggers/analysers from the default config so the console summary and the
        // BenchmarkDotNet.Artifacts/results/*.md (the source for docs/benchmarks.md) look standard.
        WithOptions(ConfigOptions.Default);
    }
}

/// <summary>
/// Builds opaque JSON payloads of a target size and the canonical event-shaped <see cref="EventData"/> the
/// benchmarks append. Payload shape is deliberately JSON (the real consumer shape) so compression ratios
/// reflect reality, not an adversarial incompressible blob.
/// </summary>
internal static class Payloads
{
    // The encryption passphrase used by every file-backed benchmark store. A fixed throwaway value: these
    // databases live under the OS temp dir and are deleted in [GlobalCleanup]; nothing here is a secret.
    internal const string Password = "benchmark-throwaway-key";

    /// <summary>
    /// A realistic JSON payload whose UTF-8 length is approximately <paramref name="targetBytes"/>. A small
    /// fixed envelope of fields plus a repeated-but-not-trivial "notes" string so zstd sees real-world
    /// structure (compressible, but not a single run of one byte).
    /// </summary>
    internal static string Json(int targetBytes)
    {
        // Fill the bulk of the payload with lorem-like words so the compressor faces realistic redundancy.
        var notes = new StringBuilder(targetBytes);
        var word = 0;
        while (notes.Length < targetBytes)
        {
            notes.Append(LoremWords[word % LoremWords.Length]);
            notes.Append(' ');
            word++;
        }

        var payload = JsonSerializer.Serialize(new
        {
            kind = "metric.sampled",
            host = "bench-host-01",
            seq = word,
            value = 42.5,
            tags = Tags,
            notes = notes.ToString(),
        });
        return payload;
    }

    // Hoisted out of the anonymous object so it is allocated once, not per Json() call (CA1861).
    private static readonly string[] Tags = ["env:bench", "tier:hot"];

    /// <summary>A tiny fixed event payload (~40 bytes) for append/read tiers where payload size is not the variable.</summary>
    internal static string SmallJson(long amount) =>
        JsonSerializer.Serialize(new { amount, op = "credit" });

    internal static EventData Event(string streamId, string payload) => new()
    {
        StreamId = streamId,
        Kind = "bench.recorded.v1", // a published kind is forever (ADR-0001) — fine for a fixed bench kind.
        Payload = payload,
        SchemaVersion = 1,
    };

    private static readonly string[] LoremWords =
    [
        "lorem", "ipsum", "dolor", "sit", "amet", "consectetur", "adipiscing", "elit", "sed", "do",
        "eiusmod", "tempor", "incididunt", "ut", "labore", "et", "dolore", "magna", "aliqua", "enim",
    ];
}

/// <summary>
/// A minimal counting projection used to measure fold/replay throughput. It does the same shape of work a
/// real fold does — parse the payload, dispatch on kind, mutate a small in-memory aggregate, advance
/// Position — and supports snapshotting so the snapshot-accelerated replay tier can resume from a blob.
/// Deterministic and allocation-light so the measurement reflects Metatron's replay machinery, not a
/// pathological consumer fold.
/// </summary>
internal sealed class CountingProjection : IProjection, ISnapshotable
{
    private long _count;
    private long _sum;

    public string Name => "bench.counting";

    public long Position { get; private set; }

    public long Count => _count;

    public long Sum => _sum;

    public void Reset()
    {
        _count = 0;
        _sum = 0;
        Position = 0;
    }

    public void Apply(EventEnvelope @event)
    {
        // Real fold work: parse the opaque JSON and fold one field. Utf8 parse over the string mirrors a
        // typical consumer projection without pulling in a heavyweight model.
        using var doc = JsonDocument.Parse(@event.Payload);
        if (doc.RootElement.TryGetProperty("amount", out var amount))
            _sum += amount.GetInt64();
        _count++;
        Position = @event.Sequence;
    }

    public byte[] CaptureState() =>
        JsonSerializer.SerializeToUtf8Bytes(new { Position, Count = _count, Sum = _sum });

    public void RestoreState(byte[] state)
    {
        using var doc = JsonDocument.Parse(state);
        Position = doc.RootElement.GetProperty(nameof(Position)).GetInt64();
        _count = doc.RootElement.GetProperty(nameof(Count)).GetInt64();
        _sum = doc.RootElement.GetProperty(nameof(Sum)).GetInt64();
    }
}

/// <summary>
/// Creates and deletes throwaway database files under the OS temp directory. Every file-backed benchmark
/// routes its temp paths through here so <c>[GlobalCleanup]</c> can delete the database AND its WAL/SHM
/// sidecars with no leftover files and no raw exceptions (a delete of an absent file is a no-op).
/// </summary>
internal static class TempDb
{
    /// <summary>A unique temp path of the form <c>%TEMP%/metatron-bench-&lt;tag&gt;-&lt;guid&gt;.db</c>.</summary>
    internal static string NewPath(string tag)
    {
        var name = string.Create(CultureInfo.InvariantCulture, $"metatron-bench-{tag}-{Guid.NewGuid():N}.db");
        return Path.Combine(Path.GetTempPath(), name);
    }

    /// <summary>Deletes a database file and its <c>-wal</c>/<c>-shm</c> sidecars; never throws on a missing file.</summary>
    internal static void Delete(string? dbPath)
    {
        if (string.IsNullOrEmpty(dbPath))
            return;

        foreach (var path in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
                // A sidecar still locked by a not-yet-released pooled connection is harmless to leave for
                // the OS temp sweep; we never want cleanup itself to crash a benchmark run. (Swallowed
                // narrowly: only the file-system delete race, nothing else.)
            }
            catch (UnauthorizedAccessException)
            {
                // Same rationale as IOException: a transient lock on a temp sidecar must not fail cleanup.
            }
        }
    }

    /// <summary>Recursively deletes a key directory created by a key provider; never throws if absent.</summary>
    internal static void DeleteDirectory(string? directory)
    {
        if (string.IsNullOrEmpty(directory))
            return;

        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup (see Delete): never crash a run on a transient key-dir lock.
        }
        catch (UnauthorizedAccessException)
        {
            // Same rationale.
        }
    }
}
