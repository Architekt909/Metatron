// Sample 14 — Compression (transparent payload compression at rest).
//
// Pass a ZstdPayloadCodec and any payload of at least compressionMinBytes UTF-8 bytes is zstd-compressed
// before it's stored (ADR-0007). It is invisible to your code: ReadFrom always returns the original string,
// so fold/replay/serialization never see compression. Only the on-disk footprint changes — which is exactly
// what Maintenance.GetStreamSizes()/GetStorageStats() report (post-compression stored bytes), so a consumer
// can drive size-based retention from real numbers. (Compression runs before page-level encryption, since
// compressing ciphertext wouldn't shrink it.)
//
//   run:  dotnet run
using System.Text;
using Metatron;
using Metatron.Sqlite;

var root = Directory.CreateTempSubdirectory("metatron-sample-14-").FullName;
var dbPath = Path.Combine(root, "logs.db");
try
{
    var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbPath, Pooling = false, AllowUnencryptedAtRest = true });

    // The codec is the 4th constructor arg; compressionMinBytes (the 5th) is the threshold at or above which
    // a payload is compressed. We set 256 so our big payload is comfortably over it.
    #region scenario-codec
    using var store = new SqliteEventStore(
        factory, new SystemClock(), new GuidIdGenerator(),
        payloadCodec: new ZstdPayloadCodec(), compressionMinBytes: 256);
    #endregion

    // A large, highly compressible JSON payload (a long repetitive log line — the kind of thing zstd crushes).
    var bigText = string.Concat(Enumerable.Repeat("the quick brown fox jumps over the lazy dog. ", 400));
    var payload = $$"""{"line":"{{bigText}}"}""";
    var rawBytes = Encoding.UTF8.GetByteCount(payload);

    store.Append(new EventData { StreamId = "logs", Kind = "log.line.v1", Payload = payload, SchemaVersion = 1 });
    Console.WriteLine($"Appended one event with a raw payload of {rawBytes:N0} bytes.");

    // The read decompresses transparently — we get the exact original string back.
    var readBack = store.ReadFrom().Single().Payload;
    var roundTrips = string.Equals(readBack, payload, StringComparison.Ordinal);
    Console.WriteLine($"Read it back: {readBack.Length:N0} chars, byte-identical to what we wrote = {roundTrips}.");

    // The stored size is what's actually on disk for this stream's payloads — post-compression.
    #region scenario-sizes
    var storedBytes = store.Maintenance.GetStreamSizes().Single(s => s.StreamId == "logs").PayloadBytes;
    var stats = store.Maintenance.GetStorageStats();
    #endregion
    Console.WriteLine($"Stored payload bytes (compressed): {storedBytes:N0}  vs raw {rawBytes:N0}  " +
        $"(~{(double)rawBytes / storedBytes:F1}x smaller); db file = {stats.DatabaseFileBytes:N0} bytes, {stats.EventCount} event(s).");

    // Self-verify: the payload round-tripped exactly, and the stored bytes are smaller than the raw payload
    // (we assert a clear margin — this text compresses far better than 2x, so < raw/2 is a safe, honest bar).
    var ok = roundTrips
        && storedBytes < rawBytes / 2
        && stats.EventCount == 1;
    if (!ok)
    {
        Console.Error.WriteLine(
            $"SAMPLE 14 FAILED: expected an exact round-trip with stored bytes < raw/2; " +
            $"got roundTrips={roundTrips}, stored={storedBytes}, raw={rawBytes}, events={stats.EventCount}.");
        return 1;
    }

    Console.WriteLine("OK: the large payload round-trips exactly, and the stored bytes are well below the raw size.");
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}
