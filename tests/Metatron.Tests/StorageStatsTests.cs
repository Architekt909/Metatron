using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Size introspection + space reclaim (Metatron ADR-0007): the maintenance door reports DB size, event
/// counts/bounds, and per-stream byte counts, and reclaim after truncation actually returns space to the OS.
/// </summary>
public sealed class StorageStatsTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    // A second factory on the fixture's file, for out-of-band SQL.
    private static SqliteConnectionFactory RawFactory(TempEventStore fixture) =>
        new(new SqliteDatabaseOptions { DataSource = fixture.DbFile, Pooling = false, AllowUnencryptedAtRest = true });

    private static EventData Data(string stream, string payload) => new()
    {
        StreamId = stream,
        Kind = "k",
        Payload = payload,
        SchemaVersion = 1,
    };

    [Fact]
    public void Stats_report_counts_and_bounds()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        for (var i = 0; i < 5; i++)
            fixture.Store.Append(Data("s", """{"n":1}"""));

        var stats = fixture.Store.Maintenance.GetStorageStats();

        stats.EventCount.Should().Be(5);
        stats.LowestSequence.Should().Be(1);
        stats.HighestSequence.Should().Be(5);
        stats.WalFileBytes.Should().BePositive("the appends live in the write-ahead log until a checkpoint")
            .And.Be(new FileInfo(fixture.DbFile + "-wal").Length, "it is the -wal sidecar's size on disk");

        // After a truncating checkpoint every page is in the .db file, so its logical size is the file's length.
        SqliteRaw.Exec(RawFactory(fixture), "PRAGMA wal_checkpoint(TRUNCATE);");
        var checkpointed = fixture.Store.Maintenance.GetStorageStats();
        checkpointed.DatabaseFileBytes.Should().BePositive().And.Be(new FileInfo(fixture.DbFile).Length);
        checkpointed.WalFileBytes.Should().Be(0, "a truncating checkpoint empties the write-ahead log");
    }

    [Fact]
    public void Stream_sizes_count_the_stored_utf8_bytes_of_a_verbatim_non_ascii_payload()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        const string payload = """{"text":"é"}""";
        fixture.Store.Append(Data("s", payload));

        var size = fixture.Store.Maintenance.GetStreamSizes().Should().ContainSingle().Subject;

        size.PayloadBytes.Should().Be(System.Text.Encoding.UTF8.GetByteCount(payload),
            "PayloadBytes counts stored bytes, and 'é' is two bytes in UTF-8, not one character");
    }

    [Fact]
    public void Empty_store_reports_zero_bounds()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());

        var stats = fixture.Store.Maintenance.GetStorageStats();

        stats.EventCount.Should().Be(0);
        stats.LowestSequence.Should().Be(0);
        stats.HighestSequence.Should().Be(0);
    }

    [Fact]
    public void Stream_sizes_account_per_stream()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        fixture.Store.Append(Data("a", """{"n":1}"""));
        fixture.Store.Append(Data("a", """{"n":2}"""));
        fixture.Store.Append(Data("b", """{"n":3}"""));

        var sizes = fixture.Store.Maintenance.GetStreamSizes();

        sizes.Should().ContainSingle(s => s.StreamId == "a").Which.EventCount.Should().Be(2);
        sizes.Should().ContainSingle(s => s.StreamId == "b").Which.EventCount.Should().Be(1);
        // Each payload is 7 bytes of verbatim UTF-8 ({"n":1}), stored uncompressed and unencrypted.
        sizes.Single(s => s.StreamId == "a").PayloadBytes.Should().Be(14);
        sizes.Single(s => s.StreamId == "b").PayloadBytes.Should().Be(7);
    }

    [Fact]
    [Trait("Category", "Release")] // 62 s on the Mac, suite of 2026-11-09
    public void Reclaim_after_truncation_shrinks_the_database()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        // ~2 KB each so truncating most rows frees real pages.
        for (var i = 1; i <= 200; i++)
            fixture.Store.Append(Data("s", $$"""{"i":{{i}},"text":"{{new string('a', 2000)}}"}"""));
        var before = fixture.Store.Maintenance.GetStorageStats().DatabaseFileBytes;

        var removed = fixture.Store.Maintenance.TruncateBelow(keepFromSequence: 190, coveredThroughSequence: 189);
        fixture.Store.Maintenance.Reclaim();
        var after = fixture.Store.Maintenance.GetStorageStats().DatabaseFileBytes;

        removed.Should().Be(189);
        after.Should().BeLessThan(before);
        fixture.Store.Maintenance.GetStorageStats().WalFileBytes.Should().Be(0, "Reclaim ends with a truncating checkpoint");
        fixture.Store.ReadFrom(0).Should().HaveCount(11);
    }
}
