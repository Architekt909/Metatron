using System.Security.Cryptography;
using Metatron.Projections;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Crypto-shredding (Metatron ADR-0018) over a real database: payloads encrypt at rest under
/// per-stream data keys and round-trip exactly (including across restarts); shredding a scope turns its
/// payloads into the single defined marker while envelopes stay readable; replay over a shredded stream
/// is DETERMINISTIC (the oracle case — same fold, twice, identical) and replay-to-sequence stays exact
/// for unaffected streams; the ADR-0017 chain stays valid through a shred (it hashes stored ciphertext);
/// appends to a forgotten scope fail closed; rewrite-after-shred is the hard-delete companion; and every
/// wrong-key/missing-key path fails loudly, never as garbage.
/// </summary>
public sealed class ShreddingOracleTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(string stream, int n, string? pad = null) => new()
    {
        StreamId = stream,
        Kind = "test.n.v1",
        Payload = pad is null ? $$"""{"n":{{n}}}""" : $$"""{"n":{{n}},"pad":"{{pad}}"}""",
        SchemaVersion = 1,
    };

    [Fact]
    public void Encrypted_payloads_round_trip_and_are_ciphertext_at_rest()
    {
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
        using var store = new SqliteEventStore(
            factory, new ManualClock(Origin), new MonotonicIdGenerator(),
            new ZstdPayloadCodec(), compressionMinBytes: 64, payloadKeyProvider: new InMemoryKeyProvider());

        var small = store.Append(Data("a", 1));                          // below min ⇒ encrypted-verbatim, AAD-bound (codec 4)
        var big = store.Append(Data("a", 2, new string('x', 300)));      // above min ⇒ encrypted-compressed, AAD-bound (codec 5)

        var read = store.ReadFrom(0);
        read[0].Payload.Should().Be(small.Payload);
        read[1].Payload.Should().Be(big.Payload);

        // At rest both rows are AES-GCM BLOBs, never plaintext — and the codec markers are the published
        // stream_id-AAD-bound ids (ADR-0036): 4 = encrypted-verbatim, 5 = encrypted-compressed. The codec id and the
        // column type are only labels, so the stored bytes are searched for the plaintext too.
        using var conn = factory.Open();
        using var cmd = conn.CreateCommand();
        // One row per event, in append order: the codec id, SQLite's storage class of the payload, and its raw bytes.
        cmd.CommandText = "SELECT payload_codec, typeof(payload), payload FROM events ORDER BY sequence;";
        using var reader = cmd.ExecuteReader();
        reader.Read().Should().BeTrue();
        reader.GetInt64(0).Should().Be(4);
        reader.GetString(1).Should().Be("blob");
        reader.GetFieldValue<byte[]>(2).AsSpan().IndexOf("\"n\":1"u8).Should().Be(-1, "the small payload is stored as ciphertext");
        reader.Read().Should().BeTrue();
        reader.GetInt64(0).Should().Be(5);
        reader.GetString(1).Should().Be("blob");
        var stored = reader.GetFieldValue<byte[]>(2);
        stored.AsSpan().IndexOf("\"n\":2"u8).Should().Be(-1, "the large payload is stored as ciphertext");
        stored.AsSpan().IndexOf("xxxxxxxxxxxxxxxx"u8).Should().Be(-1, "the large payload's padding is stored as ciphertext");
    }

    [Fact]
    [Trait("Platform", "Windows")] // Windows-only branch: `scripts/test-full.cs --windows-only` runs it on Windows
    public void A_dpapi_payload_provider_mints_the_scope_kek_and_appends_on_windows()
    {
        // ADR-0076: the per-scope KEK name contains ':' ("metatron-scope-kek:<scope>"), which is illegal in a Windows
        // file name, so the DPAPI provider must store it under a filename-safe name. Otherwise the FIRST scoped append
        // with a raw DPAPI payload provider throws, and propagating crypto-shred cannot work at all on DPAPI's only
        // platform. The append succeeds and round-trips.
        if (!OperatingSystem.IsWindows())
            return;   // DpapiKeyProvider is Windows-only (the guard also satisfies CA1416 for the calls below)

        using var path = new TempDbPath();
        using var keyDir = new TempDirectory("metatron-dpapi-keys-");
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new DpapiKeyProvider(keyDir.Path));

        var appended = store.Append(Data("a", 1));   // mints the per-stream data key + wraps it under the scope-KEK
        store.ReadFrom(0).Single().Payload.Should().Be(appended.Payload, "the encrypted payload round-trips under the Windows-safe scope-KEK");
    }

    [Fact]
    public void Data_keys_survive_restart_through_the_wrapped_key_table()
    {
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
        var clock = new ManualClock(Origin);
        var ids = new MonotonicIdGenerator();

        using (var store = new SqliteEventStore(factory, clock, ids, payloadKeyProvider: new InMemoryKeyProvider()))
            store.Append(Data("a", 7));

        // A fresh store + a fresh provider instance (InMemoryKeyProvider derives the same master from the
        // name): the data key must come back through unwrap, not from any in-memory state.
        using (var store = new SqliteEventStore(factory, clock, ids, payloadKeyProvider: new InMemoryKeyProvider()))
            store.ReadFrom(0).Single().Payload.Should().Be("""{"n":7}""");
    }

    [Fact]
    public void Shredding_forgets_one_stream_keeps_the_rest_and_replay_stays_deterministic()
    {
        using var temp = NewEncryptedStore();
        temp.Store.Append(Data("doomed", 10));
        temp.Store.Append(Data("kept", 1));
        temp.Store.Append(Data("doomed", 20));
        temp.Store.Append(Data("kept", 2));

        temp.Store.Maintenance.ShredStreamKey("doomed");

        var read = temp.Store.ReadFrom(0);
        // The defined marker — never garbage bytes — and ONLY for the shredded scope.
        read[0].Payload.Should().Be(ShreddedPayload.Json);
        read[2].Payload.Should().Be(ShreddedPayload.Json);
        read[1].Payload.Should().Be("""{"n":1}""");
        read[3].Payload.Should().Be("""{"n":2}""");
        // Envelope metadata survives shredding: the log's structure is intact.
        read[0].StreamId.Should().Be("doomed");
        read[0].Kind.Should().Be("test.n.v1");
        read[0].Sequence.Should().Be(1);

        // THE ORACLE CASE: a shred-tolerant projection folds to the same state, every time, and
        // replay-to-sequence stays exact for the unaffected stream.
        long FoldSum()
        {
            var projection = new ShredTolerantSum();
            new Replayer(temp.Store).Rebuild(projection);
            return projection.Sum;
        }

        FoldSum().Should().Be(3, "only the kept stream still contributes");
        FoldSum().Should().Be(3, "replay over a shredded stream is deterministic");

        var asOf = new Replayer(temp.Store).RebuildEphemeral(() => new ShredTolerantSum(), throughSequence: 2);
        asOf.Sum.Should().Be(1, "time-travel over the unaffected stream is still exact");
    }

    [Fact]
    public void Shredding_never_breaks_the_tamper_evident_chain()
    {
        using var temp = NewEncryptedStore();
        temp.Store.Append(Data("doomed", 1));
        temp.Store.Append(Data("kept", 2));
        temp.Store.VerifyIntegrity().IsValid.Should().BeTrue();

        temp.Store.Maintenance.ShredStreamKey("doomed");

        // The chain hashes STORED ciphertext (ADR-0017, decided with this ADR as input): the events
        // table is untouched by a shred, so verification still passes — forgetting is not tampering.
        temp.Store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    public void Appending_to_a_shredded_scope_fails_closed()
    {
        using var temp = NewEncryptedStore();
        temp.Store.Append(Data("doomed", 1));
        temp.Store.Maintenance.ShredStreamKey("doomed");

        var append = () => temp.Store.Append(Data("doomed", 2));
        append.Should().Throw<InvalidOperationException>().WithMessage("*shredded*");
    }

    [Fact]
    public void Rewrite_after_shred_is_the_hard_delete_companion()
    {
        using var temp = NewEncryptedStore();
        temp.Store.Append(Data("doomed", 1));
        temp.Store.Append(Data("kept", 2));
        temp.Store.Maintenance.ShredStreamKey("doomed");

        // EDPB-honest hard delete: replace the orphaned ciphertext with an explicit plaintext marker.
        temp.Store.Maintenance.RewritePayload(1, """{"redacted":true}""");

        temp.Store.ReadFrom(0)[0].Payload.Should().Be("""{"redacted":true}""");
        temp.Store.VerifyIntegrity().IsValid.Should().BeTrue("the rewrite re-anchored the chain as usual");
    }

    [Fact]
    public void Wrong_or_missing_master_keys_fail_loudly_never_as_garbage()
    {
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
        var clock = new ManualClock(Origin);
        var ids = new MonotonicIdGenerator();
        using var rightDir = new TempDirectory("metatron-shred-");
        using var wrongDir = new TempDirectory("metatron-shred-");

        using (var store = new SqliteEventStore(factory, clock, ids, payloadKeyProvider: new UnprotectedFileKeyProvider(rightDir.Path)))
            store.Append(Data("a", 1));

        // No provider at all: encrypted rows are unreadable BY CONFIGURATION, said plainly.
        using (var store = new SqliteEventStore(factory, clock, ids))
        {
            var read = () => store.ReadFrom(0);
            read.Should().Throw<InvalidOperationException>().WithMessage("*payloadKeyProvider*");
        }

        // The WRONG master key: AES-GCM authentication fails the unwrap — an exception, never plaintext.
        using (var store = new SqliteEventStore(factory, clock, ids, payloadKeyProvider: new UnprotectedFileKeyProvider(wrongDir.Path)))
        {
            var read = () => store.ReadFrom(0);
            read.Should().Throw<CryptographicException>();
        }
    }

    [Fact]
    public void Shredding_is_idempotent()
    {
        using var temp = NewEncryptedStore();
        temp.Store.Append(Data("doomed", 1));

        temp.Store.Maintenance.ShredStreamKey("doomed");
        var second = () => temp.Store.Maintenance.ShredStreamKey("doomed"); // already forgotten — a no-op, not a throw
        second.Should().NotThrow();

        temp.Store.ReadFrom(0).Single().Payload.Should().Be(ShreddedPayload.Json);
        temp.Store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    public void Shredding_a_scope_with_no_events_still_forgets_it_so_future_appends_fail_closed()
    {
        using var temp = NewEncryptedStore();
        temp.Store.Append(Data("other", 1));

        var shredGhost = () => temp.Store.Maintenance.ShredStreamKey("ghost"); // never written to
        shredGhost.Should().NotThrow();

        // The tombstone is now in place: a forgotten scope can never quietly accumulate new secrets.
        var append = () => temp.Store.Append(Data("ghost", 2));
        append.Should().Throw<InvalidOperationException>().WithMessage("*shredded*");
        temp.Store.ReadFrom(0).Single().Payload.Should().Be("""{"n":1}"""); // the real stream is untouched
    }

    [Fact]
    public void Shredding_multiple_scopes_forgets_each_and_leaves_the_rest()
    {
        using var temp = NewEncryptedStore();
        temp.Store.Append(Data("a", 1));
        temp.Store.Append(Data("b", 2));
        temp.Store.Append(Data("c", 3));

        temp.Store.Maintenance.ShredStreamKey("a");
        temp.Store.Maintenance.ShredStreamKey("b");

        var read = temp.Store.ReadFrom(0);
        read[0].Payload.Should().Be(ShreddedPayload.Json);
        read[1].Payload.Should().Be(ShreddedPayload.Json);
        read[2].Payload.Should().Be("""{"n":3}""");
        temp.Store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    public void A_scope_shredded_before_archiving_exports_the_marker_never_the_secret()
    {
        using var temp = NewEncryptedStore();
        temp.Store.Append(Data("doomed", 1));
        temp.Store.Append(Data("kept", 2));
        temp.Store.Maintenance.ShredStreamKey("doomed");

        // Encrypted store -> the plaintext-export guard applies; this test deliberately acknowledges it to
        // assert what a sanctioned archive contains for a shredded scope.
        var archive = temp.Store.Maintenance.ArchiveSegment(1, 2, allowPlaintextExport: true);

        // The cold archive serializes the READ payloads — a shredded scope leaves only the marker, so the
        // forgotten secret can never be resurrected from the archive (ADR-0018 over ADR-0007).
        var read = SegmentArchive.Read(archive.Path);
        read[0].Payload.Should().Be(ShreddedPayload.Json);
        read[1].Payload.Should().Be("""{"n":2}""");
    }

    [Trait("Category", "Stress")]
    [Fact]
    public void A_shred_concurrent_with_reads_is_atomic_no_live_key_survives_in_the_cache()
    {
        // ADR-0044: the per-scope data-key cache poisoning must be atomic with the DB tombstone. A reader that fetches
        // the key concurrently with a shred must observe a CONSISTENT view — the live key (its read ordered
        // before the shred) or the shredded marker (ordered after) — and CRUCIALLY, once the shred has taken
        // effect no later read may serve a stale LIVE key out of the cache. Without this, poisoning the cache in a
        // separate gate hold AFTER the commit leaves a window where a reader caches/serves a stale live key
        // after the row was shredded. This drives that race hard and asserts no leak and no garbage.
        for (var round = 0; round < 40; round++)
        {
            using var temp = NewEncryptedStore();
            const string secret = "round-secret-payload";
            // Seed the doomed stream and a kept control stream; prime the cache so a live key is resident.
            temp.Store.Append(new EventData { StreamId = "doomed", Kind = "test.n.v1", Payload = $$"""{"v":"{{secret}}"}""", SchemaVersion = 1 });
            temp.Store.Append(Data("kept", 1));
            temp.Store.ReadFrom(0); // prime: the doomed scope's live data key is now cached

            using var shredObserved = new ManualResetEventSlim(false);
            var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var stop = false;

            // Several readers spin on the doomed stream's payload throughout the shred.
            var readers = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
            {
                while (!Volatile.Read(ref stop))
                {
                    try
                    {
                        // Sampled BEFORE the read starts. A read that began before the shred committed may still
                        // return the live payload after another reader has seen the marker: it is ordered before the
                        // shred, which is correct. Only a read that STARTS after the marker was seen is ordered after
                        // the shred, so only that read must never return the live payload.
                        var shredSeenBeforeThisRead = shredObserved.IsSet;
                        var payload = temp.Store.ReadFrom(0)[0].Payload;
                        var isMarker = ShreddedPayload.IsShredded(payload);
                        if (isMarker)
                            shredObserved.Set();
                        else if (shredSeenBeforeThisRead)
                            // The shred had already been observed by a reader when this read began, yet the cache
                            // handed back the live key: exactly the ADR-0044 stale-key leak.
                            failures.Enqueue($"served live payload to a read that started AFTER the shred was observed: {payload}");
                        else if (!string.Equals(payload, $$"""{"v":"{{secret}}"}""", StringComparison.Ordinal))
                            failures.Enqueue($"served neither the live secret nor the marker: {payload}");
                    }
                    catch (Exception ex)
                    {
                        // A shred must never surface as a crypto/garbage error on the read path.
                        failures.Enqueue($"read threw {ex.GetType().Name}: {ex.Message}");
                        return;
                    }
                }
            })).ToList();

            foreach (var reader in readers)
                reader.Start();

            Thread.Yield();
            temp.Store.Maintenance.ShredStreamKey("doomed");
            shredObserved.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("a reader should observe the shredded marker");

            // Let the readers keep racing briefly AFTER the shred to expose any stale-key leak, then stop.
            Thread.Sleep(20);
            Volatile.Write(ref stop, true);
            foreach (var reader in readers)
                reader.Join();

            failures.Should().BeEmpty($"round {round}: a shred concurrent with reads must be atomic — {string.Join(" | ", failures)}");

            // Final state is unambiguous: the marker, a valid chain, the kept stream untouched.
            var read = temp.Store.ReadFrom(0);
            read[0].Payload.Should().Be(ShreddedPayload.Json);
            read[1].Payload.Should().Be("""{"n":1}""");
            temp.Store.VerifyIntegrity().IsValid.Should().BeTrue();
        }
    }

    private static TempEventStore NewEncryptedStore() =>
        new(new ManualClock(Origin), new MonotonicIdGenerator(),
            codec: new ZstdPayloadCodec(), compressionMinBytes: 64, payloadKeyProvider: new InMemoryKeyProvider());

    /// <summary>A projection that tolerates the shredded marker — the contract ADR-0018 asks of consumers.</summary>
    private sealed class ShredTolerantSum : IProjection
    {
        public string Name => "test.shredsum";

        public long Position { get; private set; }

        public long Sum { get; private set; }

        public void Reset()
        {
            Position = 0;
            Sum = 0;
        }

        public void Apply(EventEnvelope @event)
        {
            Position = @event.Sequence;
            if (ShreddedPayload.IsShredded(@event.Payload))
                return; // the meaning of this event was deliberately forgotten — skip, deterministically

            using var doc = System.Text.Json.JsonDocument.Parse(@event.Payload);
            Sum += doc.RootElement.GetProperty("n").GetInt64();
        }
    }

}
