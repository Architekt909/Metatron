using CsCheck;
using Metatron.Projections;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Transparent payload compression (Metatron ADR-0007): zstd-encoded payloads round-trip unchanged, shrink
/// on disk, stay invisible to replay, coexist with encryption, and — crucially — leave older verbatim rows
/// readable after a codec is introduced (the per-row codec marker).
/// </summary>
public sealed class PayloadCompressionTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(string payload) => new()
    {
        StreamId = "s",
        Kind = "k",
        Payload = payload,
        SchemaVersion = 1,
    };

    // A large, highly-compressible JSON value so the codec has something real to crush.
    private static string BigJson(char fill = 'a') => $$"""{"text":"{{new string(fill, 5000)}}"}""";

    [Fact]
    public void Compressed_payload_round_trips_unchanged()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator(), codec: new ZstdPayloadCodec());
        var payload = BigJson();

        fixture.Store.Append(Data(payload));

        SqliteRaw.ReadPayloadCodec(RawFactory(fixture), 1).Should().Be(1, "a payload over the threshold is stored zstd-encoded");
        fixture.Store.ReadFrom(0).Single().Payload.Should().Be(payload);
    }

    [Fact]
    public void A_codec_on_a_reserved_marker_is_rejected_at_construction()
    {
        // Markers 0 (stored-verbatim) and 2-5 (the store's encrypted framings) are reserved;
        // a consumer codec claiming one would write an ambiguous, unreadable on-disk marker (a payload decoded as
        // the wrong framing forever). The store must reject it at construction, not silently corrupt its format.
        foreach (var reserved in new byte[] { 0, 2, 3, 4, 5 })
        {
            using var path = new TempDbPath();
            var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, AllowUnencryptedAtRest = true, Pooling = false });
            var act = () => new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator(), payloadCodec: new FixedMarkerCodec(reserved));
            act.Should().Throw<ArgumentException>($"codec id {reserved} is store-reserved").WithMessage("*reserved*");
        }
    }

    // A minimal codec that claims an arbitrary CodecId (round-trips bytes verbatim) — for the reserved-marker guard.
    private sealed class FixedMarkerCodec(byte id) : IPayloadCodec
    {
        public byte CodecId => id;
        public byte[] Encode(ReadOnlySpan<byte> plaintext) => plaintext.ToArray();
        public byte[] Decode(ReadOnlySpan<byte> encoded) => encoded.ToArray();
    }

    [Fact]
    public void Compression_shrinks_stored_bytes()
    {
        var payload = BigJson();

        using var plain = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        plain.Store.Append(Data(payload));
        var plainBytes = plain.Store.Maintenance.GetStreamSizes().Single().PayloadBytes;

        using var zstd = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator(), codec: new ZstdPayloadCodec());
        zstd.Store.Append(Data(payload));
        var zstdBytes = zstd.Store.Maintenance.GetStreamSizes().Single().PayloadBytes;

        // ~5–10× is expected on JSON text; assert a conservative 2× so the test is not brittle.
        zstdBytes.Should().BeLessThan(plainBytes / 2);
    }

    [Fact]
    public void Small_payloads_below_the_threshold_are_stored_verbatim()
    {
        using var fixture = new TempEventStore(
            new ManualClock(Origin), new MonotonicIdGenerator(), codec: new ZstdPayloadCodec(), compressionMinBytes: 256);

        fixture.Store.Append(Data("""{"n":1}"""));

        SqliteRaw.ReadPayloadCodec(RawFactory(fixture), 1).Should().Be(0, "a payload below the threshold is stored verbatim");
        fixture.Store.ReadFrom(0).Single().Payload.Should().Be("""{"n":1}""");
    }

    [Fact]
    public void Verbatim_rows_stay_readable_after_a_codec_is_added_later()
    {
        using var path = new TempDbPath();

        // Written with NO codec — every row is stored verbatim (codec marker 0)...
        using (var plain = Open(path.DbFile, codec: null))
            plain.Append(Data(BigJson()));

        // ...then reopened WITH a codec. The pre-existing verbatim row must still read back unchanged.
        using var withCodec = Open(path.DbFile, codec: new ZstdPayloadCodec());
        withCodec.ReadFrom(0).Single().Payload.Should().Be(BigJson());
    }

    [Fact]
    public void Compression_is_invisible_to_replay()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator(), codec: new ZstdPayloadCodec());
        foreach (var n in new[] { 3, 5, 7, 11 })
            fixture.Store.Append(Data($$"""{"n":{{n}}}"""));

        var projection = new SummingProjection();
        new Replayer(fixture.Store).Rebuild(projection);

        projection.Sum.Should().Be(26);
    }

    [Fact]
    public void Compression_coexists_with_payload_encryption()
    {
        // Payload encryption over compressed bytes is its own stored framing (codec 5: compress, then encrypt under the
        // stream's key), decoded in the reverse order. Page encryption would not reach this code at all: it encrypts
        // the file below SQLite.
        using var fixture = new TempEventStore(
            new ManualClock(Origin), new MonotonicIdGenerator(), codec: new ZstdPayloadCodec(), payloadKeyProvider: new InMemoryKeyProvider());
        var payload = BigJson();

        fixture.Store.Append(Data(payload));

        SqliteRaw.ReadPayloadCodec(RawFactory(fixture), 1).Should().Be(5, "the row is compressed, then encrypted");
        fixture.Store.ReadFrom(0).Single().Payload.Should().Be(payload);
    }

    [Fact]
    public void The_compression_threshold_is_exact_at_the_byte_boundary()
    {
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true };
        using var store = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            new ZstdPayloadCodec(), compressionMinBytes: 256);

        var justUnder = new string('a', 255); // 255 UTF-8 bytes — one below the threshold
        var atThreshold = new string('a', 256); // exactly the threshold
        store.Append(Data(justUnder));   // seq 1 → verbatim
        store.Append(Data(atThreshold)); // seq 2 → compressed

        var factory = new SqliteConnectionFactory(options);
        SqliteRaw.ReadPayloadCodec(factory, 1).Should().Be(0, "below the threshold (255 < 256) is stored verbatim");
        SqliteRaw.ReadPayloadCodec(factory, 2).Should().Be(1, "at the threshold (256 >= 256) the zstd codec kicks in");

        var read = store.ReadFrom(0); // both paths still round-trip exactly
        read[0].Payload.Should().Be(justUnder);
        read[1].Payload.Should().Be(atThreshold);
    }

    [Fact]
    public void A_truncated_compressed_payload_fails_loud_on_read()
    {
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true };
        using var store = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            new ZstdPayloadCodec(), compressionMinBytes: 8);
        store.Append(Data(BigJson())); // compressed (codec 1)

        // Chop the zstd frame in half — decode must fail loudly, never return a partial/garbage payload.
        var factory = new SqliteConnectionFactory(options);
        var blob = SqliteRaw.ReadPayloadBlob(factory, 1);
        SqliteRaw.WritePayloadBlob(factory, 1, Corrupt.TruncateTo(blob, blob.Length / 2));

        var act = () => store.ReadFrom();
        act.Should().Throw<InvalidDataException>("a truncated zstd frame cannot decode and must surface loudly")
            .WithMessage("a compressed payload could not be decompressed: the stored bytes are corrupt or truncated.");
    }

    [Fact]
    public void Concurrent_encode_and_decode_on_shared_codecs_round_trip_byte_exact()
    {
        // ADR-0051: the codec pools ONE Compressor/Decompressor per thread (no process-wide lock). This proves the
        // thread-confined instances are correct under heavy concurrency: many threads, each encoding then
        // decoding its own payloads on shared codec instances, must every round-trip byte-exact. A single shared
        // instance used cross-thread would corrupt output; per-thread pooling does not. (A global lock would also
        // make this correct but serial; this asserts the per-thread design stays correct.)
        var encoder = new ZstdPayloadCodec();
        var decoder = new ZstdPayloadCodec();

        var payloads = Enumerable.Range(0, 64)
            .Select(i => System.Text.Encoding.UTF8.GetBytes($$"""{"i":{{i}},"text":"{{new string((char)('a' + (i % 26)), 200 + i)}}"}"""))
            .ToArray();

        long mismatches = 0;
        Soak.RunWorkers(16, _ =>
        {
            for (var iter = 0; iter < 400; iter++)
            {
                var original = payloads[iter % payloads.Length];
                var encoded = encoder.Encode(original);
                var decoded = decoder.Decode(encoded);
                if (!decoded.AsSpan().SequenceEqual(original))
                    Interlocked.Increment(ref mismatches);
            }
        });

        mismatches.Should().Be(0, "per-thread pooled zstd instances must round-trip byte-exact under concurrency");
    }

    [Fact]
    public void Codecs_at_different_levels_on_one_thread_each_compress_correctly()
    {
        // The per-thread Compressor is rebuilt when a codec at a DIFFERENT level runs on the same thread
        // (compression is level-specific). Interleaving two levels on one thread must keep both correct.
        var fast = new ZstdPayloadCodec(1);
        var dense = new ZstdPayloadCodec(19);
        var shared = new ZstdPayloadCodec(); // default level 3 — decode is level-independent

        var payload = System.Text.Encoding.UTF8.GetBytes(BigJson());
        for (var i = 0; i < 10; i++)
        {
            shared.Decode(fast.Encode(payload)).Should().Equal(payload);
            shared.Decode(dense.Encode(payload)).Should().Equal(payload); // forces a level rebuild each alternation
        }
    }

    [Trait("Category", "Property")]
    [Fact]
    [Trait("Category", "Release")] // 46 s on the Mac, suite of 2026-11-09
    public void Property_arbitrary_payloads_round_trip_through_compression()
    {
        // Vary payload length around the 256-byte threshold so both the verbatim and compressed paths are hit.
        var genPayload = Gen.Int[0, 600].Select(len => $$"""{"t":"{{new string('x', len)}}"}""");

        genPayload.Array[0, 8].Sample(payloads =>
        {
            using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator(), codec: new ZstdPayloadCodec());
            foreach (var p in payloads)
                fixture.Store.Append(Data(p));

            return fixture.Store.ReadFrom(0).Select(e => e.Payload).SequenceEqual(payloads);
        });
    }

    // A second factory on the fixture's file, for reading the stored codec marker out of band.
    private static SqliteConnectionFactory RawFactory(TempEventStore fixture) =>
        new(new SqliteDatabaseOptions { DataSource = fixture.DbFile, Pooling = false, AllowUnencryptedAtRest = true });

    private static SqliteEventStore Open(string dbFile, IPayloadCodec? codec)
    {
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbFile, Pooling = false, AllowUnencryptedAtRest = true });
        return new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator(), codec);
    }
}
