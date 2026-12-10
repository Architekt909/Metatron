using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// <see cref="SqliteMaintenance.ArchiveSegment"/> writes a segment under a staging name that matches
/// <c>&lt;archive&gt;*.partial</c> and publishes it under the archive's name only once the compressed frame is complete
/// and flushed to disk. So a failed export leaves nothing under the final name (where <see cref="SegmentArchive"/> would
/// treat it as a finished archive) and no staging file either. A power loss after the publish is what the other two
/// steps are for: the flush puts the data on disk before the name can point at it, and the directory sync makes the
/// publish itself survive. A test process cannot cut its own power, so that part is covered by reading the code, not here.
/// </summary>
public sealed class ArchiveSegmentStagingTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    // One more event than the export reads per page, so the damaged last row fails the export after a full page has
    // already been compressed into the staging file.
    private const int EventCount = SqliteMaintenance.ArchivePageSize + 1;

    // The zstd codec compresses any payload at least this long; every payload below is longer.
    private const int CompressionMinBytes = 8;

    private static EventData Data(int n) => new()
    {
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{n}},"note":"long enough to be compressed"}""",
        SchemaVersion = 1,
    };

    [Fact]
    public void An_export_that_fails_part_way_leaves_no_archive_and_no_staging_file()
    {
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true };
        using var store = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            new ZstdPayloadCodec(), CompressionMinBytes);
        store.Append([.. Enumerable.Range(1, EventCount).Select(Data)]);

        // Cut the last row's zstd frame in half, out of band: decoding it fails, after the first page is written.
        var factory = new SqliteConnectionFactory(options);
        var blob = SqliteRaw.ReadPayloadBlob(factory, EventCount);
        SqliteRaw.WritePayloadBlob(factory, EventCount, Corrupt.TruncateTo(blob, blob.Length / 2));
        var archivePath = path.DbFile + $".seg-1-{EventCount}.ndjson.zst";

        var act = () => store.Maintenance.ArchiveSegment(1, EventCount);

        act.Should().Throw<InvalidDataException>("the damaged row cannot be decoded into the archive");
        File.Exists(archivePath).Should().BeFalse("a failed export must not leave a truncated archive under the final name");
        StagingFiles(archivePath).Should().BeEmpty("the staging file is deleted when the export fails");
    }

    [Fact]
    public void A_directory_at_the_archive_name_is_refused_naming_the_archive_and_leaves_no_staging_file()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        fixture.Store.Append(Data(1));
        fixture.Store.Append(Data(2));
        var archivePath = Path.GetFullPath(fixture.DbFile + ".seg-1-2.ndjson.zst");

        // A directory under the final name: the export itself succeeds, and only the publish onto that name, or the read
        // of what is already there, fails.
        Directory.CreateDirectory(archivePath);
        try
        {
            var act = () => fixture.Store.Maintenance.ArchiveSegment(1, 2);

            var refusal = act.Should().ThrowExactly<IOException>("a directory is not an archive").Which;
            refusal.Message.Should().Contain(archivePath);
            refusal.InnerException.Should().NotBeNull()
                .And.Match(inner => inner is IOException || inner is UnauthorizedAccessException, "the cause of the refusal stays inside it");
            StagingFiles(archivePath).Should().BeEmpty(
                "a complete archive left under a staging name is an unmanaged copy of the events the caller was never told about");
        }
        finally
        {
            Directory.Delete(archivePath);
        }
    }

    // The staging files beside the database that belong to this archive name.
    private static IEnumerable<string> StagingFiles(string archivePath) =>
        Directory.EnumerateFiles(Path.GetDirectoryName(archivePath)!, Path.GetFileName(archivePath) + "*.partial");
}
