using System.Diagnostics;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Xunit.Abstractions;

namespace Metatron.Tests.Measurements;

/// <summary>
/// The hot-path measurement harness: append throughput and read/replay
/// latency over a real temp-file database, warmup + median-of-batches. NOT a correctness test and NOT part
/// of any gate: it runs only when <c>METATRON_MEASURE=1</c> (otherwise it is reported as Skipped), because
/// wall-clock numbers on a shared box are noise, never pass/fail signal. Run explicitly with:
/// <c>$env:METATRON_MEASURE='1'; dotnet test -c Release --filter Category=Measurement --logger "console;verbosity=detailed"</c>
/// and transcribe the numbers into the relevant spec, labeled as measured.
/// </summary>
public sealed class AppendReadMeasurements(ITestOutputHelper output)
{
    private const int WarmupAppends = 1_000;
    private const int AppendsPerBatch = 2_000;
    private const int Batches = 5;

    // The bounded-read shapes a catch-up pump and a tail view issue: pages of BoundedReadSize events, one tail read
    // and one forward read from a cursor well inside the log (a mid-log seek, not the head) per round.
    private const int BoundedReadSize = 100;
    private const int BoundedReadCursor = 5_000;
    private const int BoundedReadRounds = 200;
    private const int BoundedReadsPerRound = 2;
    private const int BoundedReadOps = BoundedReadRounds * BoundedReadsPerRound;

    private static bool Enabled =>
        string.Equals(Environment.GetEnvironmentVariable("METATRON_MEASURE"), "1", StringComparison.Ordinal);

    [Trait("Category", "Measurement")]
    [SkippableFact]
    public async Task Measure_append_and_read_paths()
    {
        // Opt-in, and reported as Skipped rather than Passed when off, so a suite run never counts it as a pass.
        Skip.IfNot(Enabled, "a measurement run, not a test: set METATRON_MEASURE=1 to take the numbers (see the class docs)");

        using var path = new TempDbPath();
        // Pooling ON to mirror the production default (per-operation read opens are pool hits there).
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Password = "measure",
            Pooling = true,
        });
        var clock = new ManualClock(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var ids = new MonotonicIdGenerator();

        try
        {
            using var store = new SqliteEventStore(factory, clock, ids);

            // --- append path ---
            Append(store, WarmupAppends);
            var appendBatchMs = new List<double>(Batches);
            for (var batch = 0; batch < Batches; batch++)
            {
                var sw = Stopwatch.StartNew();
                Append(store, AppendsPerBatch);
                sw.Stop();
                appendBatchMs.Add(sw.Elapsed.TotalMilliseconds);
            }

            var appendMedian = Median(appendBatchMs);
            output.WriteLine($"append: median {appendMedian:F1} ms / {AppendsPerBatch} events = {appendMedian * 1000 / AppendsPerBatch:F1} us/append");
            output.WriteLine($"append batches (ms): {string.Join(", ", appendBatchMs.Select(m => m.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)))}");

            // --- batch append vs one-by-one (ADR-0056: one transaction / one fsync for the whole batch
            // vs one per event). Apples-to-apples on one store: each round times AppendsPerBatch single
            // appends, then one batch of the same size. The speedup is the fsync amortization the ADR promises. ---
            using (var batchStore = new TempEventStore(clock, ids))
            {
                var singleMs = new List<double>(Batches);
                var batchMs = new List<double>(Batches);
                for (var batch = 0; batch < Batches; batch++)
                {
                    var data = BuildBatch(AppendsPerBatch);

                    var sw = Stopwatch.StartNew();
                    foreach (var d in data)
                        batchStore.Store.Append(d);
                    sw.Stop();
                    singleMs.Add(sw.Elapsed.TotalMilliseconds);

                    sw.Restart();
                    batchStore.Store.Append(data);
                    sw.Stop();
                    batchMs.Add(sw.Elapsed.TotalMilliseconds);
                }

                var singleMed = Median(singleMs);
                var batchMed = Median(batchMs);
                output.WriteLine($"single appends: median {singleMed:F1} ms / {AppendsPerBatch} = {AppendsPerBatch / singleMed * 1000:F0} events/s");
                output.WriteLine($"batch append:   median {batchMed:F1} ms / {AppendsPerBatch} = {AppendsPerBatch / batchMed * 1000:F0} events/s");
                output.WriteLine($"batch speedup:  {singleMed / batchMed:F1}x (one fsync vs {AppendsPerBatch})");
            }

            // --- append with a HOSTILE notifier subscriber (ADR-0015: no-block contract, measured) ---
            await using (var notifier = new EventNotifier())
            {
                // The subscriber sleeps 5 ms per dispatch — three orders of magnitude slower than an
                // append. If notification touched the append path, throughput would crater.
                using var subscription = notifier.Subscribe(_ => Thread.Sleep(5));
                using var notified = new TempEventStore(clock, ids, notifier: notifier);
                Append(notified.Store, WarmupAppends / 2);
                var notifiedMs = new List<double>(Batches);
                for (var batch = 0; batch < Batches; batch++)
                {
                    var sw = Stopwatch.StartNew();
                    Append(notified.Store, AppendsPerBatch);
                    sw.Stop();
                    notifiedMs.Add(sw.Elapsed.TotalMilliseconds);
                }

                output.WriteLine($"append+slow-subscriber: median {Median(notifiedMs):F1} ms / {AppendsPerBatch} = {Median(notifiedMs) * 1000 / AppendsPerBatch:F1} us/append");
            }

            // --- crypto-shredding paths (ADR-0018: encrypt on append; cached unwrap on read) ---
            using (var encrypted = new TempEventStore(clock, ids, codec: null, payloadKeyProvider: new InMemoryKeyProvider()))
            {
                Append(encrypted.Store, WarmupAppends / 2);
                var encAppendMs = new List<double>(Batches);
                for (var batch = 0; batch < Batches; batch++)
                {
                    var sw = Stopwatch.StartNew();
                    Append(encrypted.Store, AppendsPerBatch);
                    sw.Stop();
                    encAppendMs.Add(sw.Elapsed.TotalMilliseconds);
                }

                output.WriteLine($"encrypted append: median {Median(encAppendMs):F1} ms / {AppendsPerBatch} = {Median(encAppendMs) * 1000 / AppendsPerBatch:F1} us/append");

                var encTotal = encrypted.Store.LastSequence;
                var encReplayMs = new List<double>(Batches);
                for (var batch = 0; batch < Batches; batch++)
                {
                    var sw = Stopwatch.StartNew();
                    var events = encrypted.Store.ReadFrom(0);
                    sw.Stop();
                    if (events.Count != encTotal)
                        throw new InvalidOperationException($"Encrypted replay read {events.Count}, expected {encTotal}.");
                    encReplayMs.Add(sw.Elapsed.TotalMilliseconds);
                }

                output.WriteLine($"encrypted replay {encTotal}: median {Median(encReplayMs):F1} ms");
            }

            // --- expected-version append path (ADR-0013/0033: MAX(sequence) check + insert in one transaction) ---
            var guardedMs = new List<double>(Batches);
            for (var batch = 0; batch < Batches; batch++)
            {
                var sw = Stopwatch.StartNew();
                for (var i = 0; i < AppendsPerBatch; i++)
                {
                    var version = store.StreamVersion("guarded");
                    store.Append(new EventData
                    {
                        StreamId = "guarded",
                        Kind = "measure.n.v1",
                        Payload = """{"n":1,"text":"a steady mid-size payload for measurement runs"}""",
                        SchemaVersion = 1,
                    }, version);
                }

                sw.Stop();
                guardedMs.Add(sw.Elapsed.TotalMilliseconds);
            }

            output.WriteLine($"guarded append (read version + append): median {Median(guardedMs):F1} ms / {AppendsPerBatch} = {Median(guardedMs) * 1000 / AppendsPerBatch:F1} us/append");

            // --- replay path (full scan over everything appended above) ---
            var total = store.LastSequence;
            var replayMs = new List<double>(Batches);
            for (var batch = 0; batch < Batches; batch++)
            {
                var sw = Stopwatch.StartNew();
                var events = store.ReadFrom(0);
                sw.Stop();
                if (events.Count != total)
                    throw new InvalidOperationException($"Replay read {events.Count}, expected {total}.");
                replayMs.Add(sw.Elapsed.TotalMilliseconds);
            }

            output.WriteLine($"replay {total}: median {Median(replayMs):F1} ms");

            // --- bounded reads (the pump/tail shapes) ---
            var boundedMs = new List<double>(Batches);
            for (var batch = 0; batch < Batches; batch++)
            {
                var sw = Stopwatch.StartNew();
                for (var i = 0; i < BoundedReadRounds; i++)
                {
                    _ = store.ReadLatest(BoundedReadSize);
                    _ = store.ReadFrom(BoundedReadCursor, BoundedReadSize);
                }

                sw.Stop();
                boundedMs.Add(sw.Elapsed.TotalMilliseconds);
            }

            output.WriteLine($"bounded reads ({BoundedReadOps} ops): median {Median(boundedMs):F1} ms = {Median(boundedMs) * 1000 / BoundedReadOps:F1} us/read");
        }
        finally
        {
            // Pooled connections hold the temp file open; clear so TempDbPath can delete it.
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
    }

    private static void Append(SqliteEventStore store, int count)
    {
        for (var i = 0; i < count; i++)
        {
            store.Append(new EventData
            {
                StreamId = "s" + (i % 8),
                Kind = "measure.n.v1",
                Payload = """{"n":1,"text":"a steady mid-size payload for measurement runs"}""",
                SchemaVersion = 1,
            });
        }
    }

    private static IReadOnlyList<EventData> BuildBatch(int count)
    {
        var data = new EventData[count];
        for (var i = 0; i < count; i++)
        {
            data[i] = new EventData
            {
                StreamId = "s" + (i % 8),
                Kind = "measure.n.v1",
                Payload = """{"n":1,"text":"a steady mid-size payload for measurement runs"}""",
                SchemaVersion = 1,
            };
        }

        return data;
    }

    private static double Median(List<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted[sorted.Count / 2];
    }
}
