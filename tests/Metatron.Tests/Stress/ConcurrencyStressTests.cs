using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests.Stress;

/// <summary>
/// At-scale endurance for the append path, the heaviest realistic posture: many concurrent
/// writers on the FULL security/storage stack — payload encryption + zstd compression + a keyed tamper-
/// evident chain — all at once. [Trait("Category","Stress")] keeps these out of the per-commit/per-push
/// gate; run them with scripts/soak.*. Deterministic on join (see <see cref="Soak"/>).
/// </summary>
[Trait("Category", "Stress")]
public sealed class ConcurrencyStressTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    // A payload comfortably over the store's default 256-byte compression threshold, so every row exercises codec 5
    // (zstd, then AES-GCM bound to the stream id). The pad is recoverable, so a correct decode round-trips it
    // byte-for-byte.
    private static EventData BigData(int worker, int i) => new()
    {
        StreamId = "w" + worker,
        Kind = "soak.v1",
        Payload = $$"""{"w":{{worker}},"i":{{i}},"pad":"{{new string('x', 300)}}"}""",
        SchemaVersion = 1,
    };

    [Fact]
    public void Sustained_concurrent_appends_on_an_encrypted_compressed_keyed_store_lose_nothing()
    {
        const int writers = 32;
        const int perWriter = 250;
        const int total = writers * perWriter; // 8,000 appends through encrypt + compress + keyed chain

        using var temp = new TempEventStore(
            new ManualClock(Origin), new MonotonicIdGenerator(),
            codec: new ZstdPayloadCodec(),
            chainKeyProvider: new InMemoryKeyProvider(),
            payloadKeyProvider: new InMemoryKeyProvider());

        Soak.RunWorkers(writers, w =>
        {
            for (var i = 0; i < perWriter; i++)
                temp.Store.Append(BigData(w, i));
        });

        var events = temp.Store.ReadFrom(0); // reading decrypts + decompresses every row — must not throw

        events.Should().HaveCount(total, "no append may be lost under contention");
        events.Select(e => e.Sequence).Should().Equal(Enumerable.Range(1, total).Select(i => (long)i),
            "sequences must be a gapless 1..N even under heavy concurrency");
        events.Select(e => e.Id).Should().OnlyHaveUniqueItems();
        temp.Store.VerifyIntegrity().IsValid.Should().BeTrue("the keyed chain must hold across the whole soak");

        // Every payload round-tripped exactly through compress+encrypt and back: the payloads read are exactly the
        // ones written, each once. Sorted, because the interleaving across writers is not deterministic.
        var expected = Enumerable.Range(0, writers).SelectMany(w => Enumerable.Range(0, perWriter).Select(i => BigData(w, i).Payload));
        events.Select(e => e.Payload).Order(StringComparer.Ordinal)
            .Should().Equal(expected.Order(StringComparer.Ordinal), "every payload decodes to exactly what was appended");

        // Stream "w0" holds exactly perWriter events, but its version is the GLOBAL sequence of its last one
        // (ADR-0033) — interleaved with the other 31 writers, so NOT perWriter. It must equal the
        // highest sequence actually recorded for that stream.
        var w0Head = events.Where(e => e.StreamId == "w0").Max(e => e.Sequence);
        temp.Store.ReadStream("w0").Should().HaveCount(perWriter);
        temp.Store.StreamVersion("w0").Should().Be(w0Head);
    }
}
