using System.Buffers.Binary;
using System.Text;
using CsCheck;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using static Metatron.Tests.Fakes.ReplicationFixture;

namespace Metatron.Tests;

/// <summary>
/// The headline durable-replication acceptance (Metatron ADR-0029), executed end to end: an encrypted store
/// replicates its physical WAL bytes to a sink; after the local disk is wiped, <c>RestoreFromArchiveAsync</c>
/// rebuilds it and the tamper-evident chain verifies. The fail-closed guarantees are exercised for real: a
/// tampered frame is rejected and the restore places nothing at its target, a generation short of its completeness
/// watermark refuses to restore (ADR-0053), and the staging files an earlier version's crashed restore left are
/// removed. The durable store is scanned to prove it carries ciphertext only, never plaintext payloads.
/// </summary>
public sealed class DurableRestoreTests
{
    // The filesystem sink's on-disk frame file name (kept in step with FileSystemReplicationSink) so the
    // frame-tamper test can flip a byte in the durable WAL bytes.
    private const string FramesFileName = "frames.wal";

    // The WAL file layout (sqlite.org/fileformat2.html#walformat): a 32-byte header carrying the page size
    // big-endian at byte 8, then frames of a 24-byte frame header followed by one page.
    private const int WalHeaderBytes = 32;
    private const int WalPageSizeOffset = 8;
    private const int WalFrameHeaderBytes = 24;

    [Fact]
    [Trait("Category", "Release")] // 19 s on the Mac, suite of 2026-11-09
    public async Task Replicated_store_restores_and_verifies_after_a_wiped_disk()
    {
        using var db = new TempDbPath();
        using var replica = new TempDirectory("metatron-replica-");
        var sink = new FileSystemReplicationSink(replica.Path);
        var keys = new InMemoryKeyProvider();

        var source = await ReplicateAsync(db.DbFile, sink, keys, eventCount: 50);

        WipeLocalDatabase(db.DbFile);
        File.Exists(db.DbFile).Should().BeFalse("the ephemeral local disk was wiped");

        (await SqliteEventStore.RestoreFromArchiveAsync(Options(db.DbFile, sink)))
            .Should().BeTrue("the sink holds a replicated generation");

        using var reopened = Reopen(db.DbFile, keys);
        reopened.VerifyIntegrity().IsValid.Should().BeTrue("the restored ledger's tamper-evident chain must verify");
        source.Should().HaveCount(50);
        reopened.ReadFrom(0).Should().Equal(source, "every replicated event is restored exactly as written");
    }

    [Fact]
    public async Task A_tampered_frame_is_rejected_so_restore_fails_closed_without_admitting_corruption()
    {
        using var db = new TempDbPath();
        using var replica = new TempDirectory("metatron-replica-");
        var sink = new FileSystemReplicationSink(replica.Path);
        var keys = new InMemoryKeyProvider();

        await ReplicateAsync(db.DbFile, sink, keys, eventCount: 50);
        WipeLocalDatabase(db.DbFile);

        // A clean dispose leaves a checkpoint-base generation (no frames) as the newest; delete it to model a
        // crash BEFORE that final checkpoint durably landed, so restore falls back to the prior generation's
        // base + shipped WAL frames — the frame-recovery path this test exercises (ADR-0029 newest-incomplete
        // fallback). Without this the tamper would target a frameless base and never reach WAL recovery.
        Directory.Delete(LatestGenerationDirectory(replica.Path), recursive: true);

        // Flip a byte in the page image of the MIDDLE frame: SQLite's cumulative frame checksum rejects that frame and
        // everything after it on recovery, so the restore TRUNCATES at the tamper point.
        FlipAByteInTheMiddleFrame(Path.Combine(LatestGenerationDirectory(replica.Path), FramesFileName));

        // The generation carries a completeness watermark (ADR-0053), so a restore that comes up SHORT of it —
        // exactly what truncating the tampered frames does — now FAILS CLOSED rather than silently admitting a
        // shorter prefix as if complete. (Both guarantees hold: SQLite rejects the corrupt frames AND the
        // manifest refuses the short result.)
        var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(Options(db.DbFile, sink));
        await restore.Should().ThrowAsync<IncompleteRestoreException>(
            "the tampered frames truncate the generation below its manifest head — fail closed, not a silent shorter restore");

        // A refused restore publishes nothing, so no tampered or shortened database is ever admitted at the target, and
        // no file of the restore's is left beside it: nothing in the folder carries the target's name.
        File.Exists(db.DbFile).Should().BeFalse("a refused restore places no database at the target");
        Directory.GetFiles(Path.GetDirectoryName(db.DbFile)!, Path.GetFileName(db.DbFile) + "*")
            .Should().BeEmpty("a refused restore leaves no -wal, no staged copy and no other file named after the target");
    }

    [Fact]
    public async Task The_durable_store_contains_ciphertext_only_never_plaintext_payloads()
    {
        using var db = new TempDbPath();
        using var replica = new TempDirectory("metatron-replica-");
        var sink = new FileSystemReplicationSink(replica.Path);
        var keys = new InMemoryKeyProvider();

        const string marker = "TOP-SECRET-PLAINTEXT-MARKER-7f3a";
        await ReplicateAsync(db.DbFile, sink, keys, eventCount: 30, payloadAt: i => $$"""{"secret":"{{marker}}","i":{{i}}}""");

        var durable = await AllDurableBytesAsync(sink);
        durable.Length.Should().BeGreaterThan(0, "the sink received the replicated bytes");
        durable.AsSpan().IndexOf(Encoding.UTF8.GetBytes(marker)).Should()
            .Be(-1, "the durable store holds page-encrypted + AES-GCM payload bytes — no plaintext payload ever appears");
    }

    [Trait("Category", "Property")]
    [Fact]
    [Trait("Category", "Release")] // 16 s on the Mac, suite of 2026-11-09
    public void Property_restore_preserves_the_exact_event_count()
    {
        // For ANY event count, replicate -> wipe -> restore yields exactly the events written, with a valid chain.
        // A full store + pump + restore cycle runs per case, so the iteration count is capped.
        Gen.Int[0, 40].Sample(count =>
        {
            using var db = new TempDbPath();
            using var replica = new TempDirectory("metatron-replica-");
            var sink = new FileSystemReplicationSink(replica.Path);
            var keys = new InMemoryKeyProvider();

            var source = ReplicateAsync(db.DbFile, sink, keys, count).GetAwaiter().GetResult();
            WipeLocalDatabase(db.DbFile);
            var restored = SqliteEventStore.RestoreFromArchiveAsync(Options(db.DbFile, sink)).GetAwaiter().GetResult();

            using var reopened = Reopen(db.DbFile, keys);
            return restored && reopened.VerifyIntegrity().IsValid
                && source.Count == count && reopened.ReadFrom(0).SequenceEqual(source);
        }, iter: 25);
    }

    [Fact]
    public async Task Restore_recovers_cleanly_when_a_prior_crashed_restore_left_staging_files()
    {
        using var db = new TempDbPath();
        using var replica = new TempDirectory("metatron-replica-");
        var sink = new FileSystemReplicationSink(replica.Path);
        var keys = new InMemoryKeyProvider();

        var source = await ReplicateAsync(db.DbFile, sink, keys, eventCount: 40);
        WipeLocalDatabase(db.DbFile);

        // An earlier version's restore staged its files as "<db>.partial" and "<db>-wal.partial" beside the target, so
        // a crash of that version could leave them behind. A restore removes those two names before it stages, and
        // completes cleanly: it never refuses over them and never reads them.
        await File.WriteAllBytesAsync(db.DbFile + ".partial", [0xDE, 0xAD, 0xBE, 0xEF]);
        await File.WriteAllBytesAsync(db.DbFile + "-wal.partial", [0x01, 0x02]);

        (await SqliteEventStore.RestoreFromArchiveAsync(Options(db.DbFile, sink)))
            .Should().BeTrue("the sink holds a replicated generation");

        File.Exists(db.DbFile + ".partial").Should().BeFalse("a restore removes an earlier version's base staging file");
        File.Exists(db.DbFile + "-wal.partial").Should().BeFalse("a restore removes an earlier version's -wal staging file");

        using var reopened = Reopen(db.DbFile, keys);
        reopened.VerifyIntegrity().IsValid.Should().BeTrue("the restored chain verifies despite the stale staging files");
        source.Should().HaveCount(40);
        reopened.ReadFrom(0).Should().Equal(source, "every replicated event is restored, uncorrupted");
    }

    [Fact]
    public async Task Restore_fails_closed_when_a_generation_falls_short_of_its_manifest_watermark()
    {
        // ADR-0053: a base restored WITHOUT all its frames is physically consistent but event-INCOMPLETE —
        // it would otherwise come up at an older state VerifyIntegrity blesses. With a recorded completeness
        // watermark, restore fails closed when the reconstructed head falls short of it.
        var baseAtThree = CreateCheckpointedBaseBytes(events: 3);

        var sink = new InMemoryReplicationSink();
        const string generation = "00000000000000000001";
        await sink.PutBaseAsync(generation, new MemoryStream(baseAtThree));
        // The manifest CLAIMS the generation reaches head 5 — but the frames carrying events 4..5 are absent
        // (modelling lost/partial frames), so a base-only restore comes up at head 3.
        await sink.PutManifestAsync(generation, new ReplicationManifest { HeadSequence = 5 });

        using var target = new TempDbPath();
        var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(Options(target.DbFile, sink));

        (await restore.Should().ThrowAsync<IncompleteRestoreException>(
            "the reconstructed head (3) is below the generation's manifest head (5) — an incomplete/frame-lost restore"))
            .Which.Message.Should().ContainAll("incomplete or stale", "head sequence 3", "expects head 5");
    }

    [Fact]
    public async Task Restore_succeeds_when_the_reconstructed_head_meets_its_manifest_watermark()
    {
        // The discriminating happy path: a base that already contains the full head, with a manifest matching it,
        // restores cleanly — the guard refuses ONLY a short reconstruction, never a complete one.
        var baseAtThree = CreateCheckpointedBaseBytes(events: 3);

        var sink = new InMemoryReplicationSink();
        const string generation = "00000000000000000001";
        await sink.PutBaseAsync(generation, new MemoryStream(baseAtThree));
        await sink.PutManifestAsync(generation, new ReplicationManifest { HeadSequence = 3 });

        using var target = new TempDbPath();
        (await SqliteEventStore.RestoreFromArchiveAsync(Options(target.DbFile, sink)))
            .Should().BeTrue("a generation whose reconstructed head meets its manifest restores cleanly");

        // The base was written without key providers, so it is reopened the same way.
        using var reopened = new SqliteEventStore(
            new SqliteConnectionFactory(Options(target.DbFile)), new ManualClock(Origin), new MonotonicIdGenerator());
        reopened.LastSequence.Should().Be(3, "the restore came up at the manifest head");
        reopened.VerifyIntegrity().IsValid.Should().BeTrue("the restored base is a valid chain");
    }

    // Opens an encrypted, replicating store, appends events (the pump ships asynchronously), and disposes — which
    // final-flushes the pump so the sink is complete on return. Returns the events as the source store read them
    // back, so a restore can be compared with exactly what was written. Each event's payload is distinct by default,
    // so a restore that lost, duplicated or reordered events cannot match.
    private static async Task<IReadOnlyList<EventEnvelope>> ReplicateAsync(
        string dbFile, IDurableReplicationSink sink, IKeyProvider keys, int eventCount, Func<int, string>? payloadAt = null)
    {
        payloadAt ??= i => $$"""{"i":{{i}}}""";
        await using var notifier = new EventNotifier();
        using var store = await OpenAfterFirstBaseAsync(Options(dbFile, sink), keys, notifier);

        for (var i = 0; i < eventCount; i++)
            store.Append(Event(payloadAt(i)));
        return store.ReadFrom(0);
    }

    // A self-contained base snapshot at head `events`: append, then Reclaim (VACUUM + wal_checkpoint(TRUNCATE),
    // allowed because no sink is configured) folds the WAL into the .db so the file alone opens at that head.
    // Used to hand-build a sink generation whose base is at a KNOWN head, independent of the live pump.
    private static byte[] CreateCheckpointedBaseBytes(int events)
    {
        using var tmp = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = tmp.DbFile,
            Password = Password,
            Pooling = false,
            JournalMode = SqliteJournalMode.Wal,
        });
        using (var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator()))
        {
            for (var i = 1; i <= events; i++)
                store.Append(Event($$"""{"i":{{i}}}"""));
            store.Maintenance.Reclaim(); // checkpoint(TRUNCATE) + VACUUM => the .db is self-contained at head `events`
        }

        return File.ReadAllBytes(tmp.DbFile);
    }

    private static string LatestGenerationDirectory(string replicaRoot) =>
        Directory.GetDirectories(replicaRoot).OrderBy(d => d, StringComparer.Ordinal).Last();

    // Flips one byte in the middle of the page image of the middle frame of a WAL file.
    private static void FlipAByteInTheMiddleFrame(string walPath)
    {
        var bytes = File.ReadAllBytes(walPath);
        var pageSize = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(WalPageSizeOffset, sizeof(int)));
        var frameBytes = WalFrameHeaderBytes + pageSize;
        var frameRegionBytes = bytes.Length - WalHeaderBytes;
        (frameRegionBytes % frameBytes).Should().Be(0, "precondition: after the header the file is whole frames");
        var middleFrame = frameRegionBytes / frameBytes / 2;
        middleFrame.Should().BeGreaterThan(0, "precondition: at least two frames, so some frames come before the tamper");

        bytes[WalHeaderBytes + (middleFrame * frameBytes) + WalFrameHeaderBytes + (pageSize / 2)] ^= 0xFF;
        File.WriteAllBytes(walPath, bytes);
    }

    private static async Task<byte[]> AllDurableBytesAsync(IDurableReplicationSink sink)
    {
        var all = new List<byte>();
        foreach (var generation in await sink.ListGenerationsAsync())
        {
            if (await sink.OpenBaseAsync(generation) is { } baseStream)
            {
                await using (baseStream.ConfigureAwait(false))
                {
                    using var buffer = new MemoryStream();
                    await baseStream.CopyToAsync(buffer);
                    all.AddRange(buffer.ToArray());
                }
            }

            all.AddRange(await sink.ReadFramesAsync(generation));
        }

        return [.. all];
    }
}
