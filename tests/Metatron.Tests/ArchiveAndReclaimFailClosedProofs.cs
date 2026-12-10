using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Metatron.Maintenance;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Microsoft.Data.Sqlite;
using ZstdSharp;

namespace Metatron.Tests;

/// <summary>
/// <see cref="SqliteMaintenance.ArchiveSegment"/> never changes a file that already sits at an archive's name. A file
/// there that holds other events than the log holds now for that range, or that is no archive at all, is refused with
/// an <see cref="IOException"/> that names it, and its bytes stay as they were; one that holds exactly the events of
/// this export is reported as the result. <see cref="SqliteMaintenance.Reclaim"/> returns only when its truncating
/// checkpoint reset the write-ahead log: while another connection holds a read on it, Reclaim throws
/// <see cref="StoreBusyException"/>. These boundaries hold as well: a range archived twice with no change returns the
/// same archive, an empty range archived twice returns, and Reclaim with no reader, on a rollback-journal store and on
/// an in-memory store returns. The content compare of two zstd streams is true exactly when they decode to the same
/// bytes, whatever level compressed them, and a stream that is not zstd is a decode error. A reader that holds only a
/// database the store's connections attach does not block Reclaim, and Reclaim's refusal does not show the query of a
/// <c>file:</c> URI data source. An archive reports the highest event it holds as its end, and an archive from
/// <see cref="long.MinValue"/> either refuses that bound or holds every event.
/// </summary>
public sealed partial class ArchiveAndReclaimFailClosedProofs
{
    // SQLITE_BUSY, SQLite's documented primary result code for a lock it could not take.
    private const int SqliteBusy = 5;

    // Two zstd compression levels far apart, for the compare facts.
    private const int FastLevel = 1;
    private const int StrongLevel = 19;

    // The name the compare's decode error gives the data it could not decode.
    private const string CompareSubject = "a test stream";

    private static readonly DateTimeOffset Origin = new(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);

    private static EventData Data(int n) => new()
    {
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
    };

    private static EventData Note(string stream, string payload) =>
        new() { StreamId = stream, Kind = "secret.note", Payload = payload, SchemaVersion = 1 };

    // A plaintext file store with no connection pool, so no idle connection holds the file.
    private static SqliteDatabaseOptions Options(string dbFile) =>
        new() { DataSource = dbFile, Pooling = false, AllowUnencryptedAtRest = true };

    // As Options, with no busy wait: a lock another connection holds is reported busy at once.
    private static SqliteDatabaseOptions FailFastOptions(string dbFile) =>
        new() { DataSource = dbFile, Pooling = false, AllowUnencryptedAtRest = true, BusyTimeoutMs = 0 };

    private static SqliteEventStore Open(SqliteDatabaseOptions options, IKeyProvider? payloadKeyProvider = null) =>
        new(new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: payloadKeyProvider);

    private static void AppendEvents(SqliteEventStore store, int count, int firstN = 1)
    {
        for (var n = firstN; n < firstN + count; n++)
            store.Append(Data(n));
    }

    // The full path an archive of [from, to] takes beside the database.
    private static string ArchivePath(string dbFile, long from, long to) =>
        Path.GetFullPath(SegmentArchive.PathFor(dbFile, from, to));

    // The staging files beside the database that belong to this archive name.
    private static IEnumerable<string> StagingFiles(string archivePath) =>
        Directory.EnumerateFiles(Path.GetDirectoryName(archivePath)!, Path.GetFileName(archivePath) + "*.partial");

    // The -wal's length on disk, or 0 when there is no -wal file.
    private static long WalLength(string dbFile)
    {
        var wal = new FileInfo(SqliteSidecar.WalPath(dbFile));
        return wal.Exists ? wal.Length : 0;
    }

    private static bool FileContains(string path, byte[] needle)
    {
        // The handle shares read, write and delete, so a SQLite connection that holds the file open does not block it.
        byte[] hay;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            hay = new byte[stream.Length];
            stream.ReadExactly(hay);
        }

        return hay.AsSpan().IndexOf(needle) >= 0;
    }

    [Fact]
    public void R01_Archiving_a_range_again_after_the_log_truncated_it_refuses_and_keeps_the_only_copy()
    {
        const int appended = 4;
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        AppendEvents(fixture.Store, appended);
        var path = ArchivePath(fixture.DbFile, 1, appended);
        fixture.Store.Maintenance.ArchiveSegment(1, appended);
        var kept = File.ReadAllBytes(path);
        fixture.Store.Maintenance.TruncateBelow(appended + 1, appended);

        var again = () => fixture.Store.Maintenance.ArchiveSegment(1, appended);

        again.Should().ThrowExactly<IOException>("the log holds none of the range, so the file is its only copy")
            .Which.Message.Should().Contain(path).And.Contain("only copy").And.Contain("left unchanged")
            .And.NotContain("run ArchiveSegment again");
        File.ReadAllBytes(path).Should().Equal(kept);
        SegmentArchive.Read(path).Should().HaveCount(appended);
    }

    [Fact]
    public void R02_Archiving_an_unchanged_range_twice_returns_the_same_archive_and_leaves_no_staging_file()
    {
        const int appended = 6;
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        AppendEvents(fixture.Store, appended);
        var first = fixture.Store.Maintenance.ArchiveSegment(1, appended);
        var kept = File.ReadAllBytes(first.Path);

        var second = fixture.Store.Maintenance.ArchiveSegment(1, appended);

        second.Path.Should().Be(first.Path);
        first.EventCount.Should().Be(appended);
        second.EventCount.Should().Be(first.EventCount);
        second.FileBytes.Should().Be(new FileInfo(second.Path).Length, "it is the size of the archive on disk");
        File.ReadAllBytes(second.Path).Should().Equal(kept);
        StagingFiles(second.Path).Should().BeEmpty();
    }

    [Fact]
    public void R03a_An_archive_made_before_more_events_were_appended_to_its_range_is_refused_and_kept()
    {
        const int firstBatch = 5;
        const int to = 10;
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        AppendEvents(fixture.Store, firstBatch);
        var path = ArchivePath(fixture.DbFile, 1, to);
        fixture.Store.Maintenance.ArchiveSegment(1, to);
        var kept = File.ReadAllBytes(path);
        AppendEvents(fixture.Store, to - firstBatch, firstN: firstBatch + 1);

        var again = () => fixture.Store.Maintenance.ArchiveSegment(1, to);

        again.Should().ThrowExactly<IOException>("the file holds fewer events of the range than the log holds now")
            .Which.Message.Should().Contain(path).And.Contain("left unchanged").And.Contain("move the existing file aside");
        File.ReadAllBytes(path).Should().Equal(kept);
        SegmentArchive.Read(path).Should().HaveCount(firstBatch);
    }

    [Fact]
    public void R03b_An_archive_whose_range_the_log_has_since_truncated_in_part_is_refused_and_kept()
    {
        const int appended = 10;
        const int keepFrom = 3;
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        AppendEvents(fixture.Store, appended);
        var path = ArchivePath(fixture.DbFile, 1, appended);
        fixture.Store.Maintenance.ArchiveSegment(1, appended);
        var kept = File.ReadAllBytes(path);
        fixture.Store.Maintenance.TruncateBelow(keepFrom, keepFrom - 1);

        var again = () => fixture.Store.Maintenance.ArchiveSegment(1, appended);

        again.Should().ThrowExactly<IOException>("the file holds events of the range that the log no longer holds")
            .Which.Message.Should().Contain(path).And.Contain("left unchanged").And.Contain("move the existing file aside");
        File.ReadAllBytes(path).Should().Equal(kept);
        SegmentArchive.Read(path).Should().HaveCount(appended);
    }

    [Fact]
    public void R04a_A_zero_byte_file_at_the_name_of_an_empty_range_is_refused_and_kept()
    {
        const int appended = 3;
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        AppendEvents(fixture.Store, appended);
        var (from, to) = (appended + 100L, appended + 200L);
        var path = ArchivePath(fixture.DbFile, from, to);
        File.WriteAllBytes(path, []);

        var archive = () => fixture.Store.Maintenance.ArchiveSegment(from, to);

        archive.Should().ThrowExactly<IOException>("a 0-byte file is not an empty archive of the range")
            .Which.Message.Should().Contain(path).And.Contain("only copy").And.Contain("left unchanged")
            .And.NotContain("run ArchiveSegment again");
        File.ReadAllBytes(path).Should().BeEmpty();
    }

    [Fact]
    public void R04b_A_three_byte_file_at_the_name_of_an_empty_range_is_refused_and_kept()
    {
        const int appended = 3;
        const int prefixBytes = 3;
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        AppendEvents(fixture.Store, appended);
        var real = fixture.Store.Maintenance.ArchiveSegment(1, appended);
        var (from, to) = (appended + 100L, appended + 200L);
        var path = ArchivePath(fixture.DbFile, from, to);
        var kept = File.ReadAllBytes(real.Path)[..prefixBytes];
        File.WriteAllBytes(path, kept);

        var archive = () => fixture.Store.Maintenance.ArchiveSegment(from, to);

        archive.Should().ThrowExactly<IOException>("the first bytes of another archive are not an empty archive of the range")
            .Which.Message.Should().Contain(path).And.Contain("only copy").And.Contain("left unchanged")
            .And.NotContain("run ArchiveSegment again");
        File.ReadAllBytes(path).Should().Equal(kept);
    }

    [Fact]
    public void R04c_Archiving_an_empty_range_twice_returns_both_times()
    {
        const int appended = 3;
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        AppendEvents(fixture.Store, appended);
        var (from, to) = (appended + 100L, appended + 200L);
        var first = fixture.Store.Maintenance.ArchiveSegment(from, to);

        var second = fixture.Store.Maintenance.ArchiveSegment(from, to);

        second.Path.Should().Be(first.Path);
        var archived = SegmentArchive.Read(second.Path);
        archived.Should().BeEmpty("the range lies above the head of the log");
        second.EventCount.Should().Be(archived.Count);
    }

    [Fact]
    public void R05_A_file_with_a_zstd_header_and_then_junk_is_refused_with_the_decode_error_inside_and_kept()
    {
        const int appended = 2;
        const int headerBytes = 8;
        const int junkBytes = 64;
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        AppendEvents(fixture.Store, appended);
        var path = ArchivePath(fixture.DbFile, 1, appended);
        var aside = path + ".aside";
        fixture.Store.Maintenance.ArchiveSegment(1, appended);
        File.Copy(path, aside);
        File.Delete(path);
        byte[] kept = [.. File.ReadAllBytes(aside)[..headerBytes], .. Enumerable.Repeat((byte)0xFF, junkBytes)];
        File.WriteAllBytes(path, kept);

        var archive = () => fixture.Store.Maintenance.ArchiveSegment(1, appended);

        var refusal = archive.Should().ThrowExactly<IOException>("the file cannot be read as an archive").Which;
        refusal.Message.Should().Contain(path).And.Contain("left unchanged").And.Contain("move the existing file aside");
        refusal.InnerException.Should().BeOfType<InvalidDataException>("the decode of the junk after the header fails");
        File.ReadAllBytes(path).Should().Equal(kept);
    }

    [Fact]
    public void R06_A_directory_at_the_archive_name_is_refused_naming_the_archive_and_leaves_no_staging_file()
    {
        const int appended = 2;
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        AppendEvents(fixture.Store, appended);
        var path = ArchivePath(fixture.DbFile, 1, appended);
        Directory.CreateDirectory(path);
        try
        {
            var archive = () => fixture.Store.Maintenance.ArchiveSegment(1, appended);

            var refusal = archive.Should().ThrowExactly<IOException>("a directory is not an archive").Which;
            refusal.Message.Should().Contain(path);
            refusal.InnerException.Should().NotBeNull()
                .And.Match(inner => inner is IOException || inner is UnauthorizedAccessException, "the cause of the refusal stays inside it");
            StagingFiles(path).Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(path);
        }
    }

    [Fact]
    public void R07_A_hard_link_to_the_archive_named_like_its_staging_file_keeps_the_archive_bytes()
    {
        const int appended = 5;
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        AppendEvents(fixture.Store, appended);
        var path = ArchivePath(fixture.DbFile, 1, appended);
        var link = path + ".partial";
        fixture.Store.Maintenance.ArchiveSegment(1, appended);
        CreateHardLink(link, path);
        fixture.Store.Maintenance.TruncateBelow(appended + 1, appended);

        var again = () => fixture.Store.Maintenance.ArchiveSegment(1, appended);

        again.Should().ThrowExactly<IOException>("the log holds none of the range, so the file is its only copy")
            .Which.Message.Should().Contain(path).And.Contain("only copy");
        SegmentArchive.Read(path).Should().HaveCount(appended);
        File.ReadAllBytes(link).Should().Equal(File.ReadAllBytes(path));
    }

    [Fact]
    public void R08_Reclaim_refuses_while_a_reader_holds_uncopied_frames_and_the_wal_does_not_grow()
    {
        const int appended = 8;
        using var path = new TempDbPath();
        var options = FailFastOptions(path.DbFile);
        using var store = Open(options);
        AppendEvents(store, appended);
        WalLength(path.DbFile).Should().BePositive("the appended frames are not yet copied into the database file");

        // The reader begins while the -wal holds uncopied frames, so its read mark is 1 or more and the first
        // checkpoint sees it.
        using var reader = HeldReader.Begin(options);
        var walBefore = WalLength(path.DbFile);

        var reclaim = store.Maintenance.Reclaim;

        ShouldBeTheBlockedCheckpoint(reclaim, options.DataSource);
        WalLength(path.DbFile).Should().BeLessThanOrEqualTo(walBefore);
    }

    [Fact]
    public void R08b_Reclaim_refuses_again_while_a_reader_on_the_database_file_stays_and_the_wal_keeps_its_length()
    {
        const int appended = 8;
        using var path = new TempDbPath();
        var options = FailFastOptions(path.DbFile);
        using var store = Open(options);
        AppendEvents(store, appended);
        SqliteRaw.Exec(new SqliteConnectionFactory(options), "PRAGMA wal_checkpoint(TRUNCATE);");
        WalLength(path.DbFile).Should().Be(0, "every frame is copied into the database file before the reader begins");

        // The reader begins on an empty -wal, so it reads the database file only.
        using var reader = HeldReader.Begin(options);
        var reclaim = store.Maintenance.Reclaim;

        ShouldBeTheBlockedCheckpoint(reclaim, options.DataSource);
        var walAfterFirst = WalLength(path.DbFile);
        ShouldBeTheBlockedCheckpoint(reclaim, options.DataSource);

        WalLength(path.DbFile).Should().Be(walAfterFirst);
    }

    [Fact]
    public void R09_Reclaim_after_a_shred_with_no_reader_empties_the_wal_of_the_wrapped_key()
    {
        using var path = new TempDbPath();
        var options = Options(path.DbFile);
        using var store = Open(options, new InMemoryKeyProvider());
        store.Append(Note("victim", """{"ssn":"123-45-6789"}"""));
        var wrapped = SqliteRaw.ReadWrappedKey(new SqliteConnectionFactory(options), "victim");
        store.Maintenance.ShredStreamKey("victim");

        var reclaim = store.Maintenance.Reclaim;

        reclaim.Should().NotThrow();
        WalLength(path.DbFile).Should().Be(0);
        var wal = SqliteSidecar.WalPath(path.DbFile);
        if (File.Exists(wal))
            FileContains(wal, wrapped).Should().BeFalse("the shredded wrapped key must not stay in the -wal");
    }

    [Fact]
    public void R10_Reclaim_after_a_shred_refuses_while_a_reader_holds_the_wal_that_still_has_the_wrapped_key()
    {
        using var path = new TempDbPath();
        var options = FailFastOptions(path.DbFile);
        using var store = Open(options, new InMemoryKeyProvider());
        store.Append(Note("victim", """{"ssn":"123-45-6789"}"""));
        var wrapped = SqliteRaw.ReadWrappedKey(new SqliteConnectionFactory(options), "victim");
        store.Maintenance.ShredStreamKey("victim");
        var wal = SqliteSidecar.WalPath(path.DbFile);
        FileContains(wal, wrapped).Should().BeTrue("the frame written before the shred still holds the wrapped key");

        // The reader begins after the shred, while the -wal holds uncopied frames.
        using var reader = HeldReader.Begin(options);
        var reclaim = store.Maintenance.Reclaim;

        ShouldBeTheBlockedCheckpoint(reclaim, options.DataSource);
        File.Exists(wal).Should().BeTrue();
    }

    [Fact]
    public void R11a_Reclaim_returns_on_a_rollback_journal_store()
    {
        const int appended = 3;
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            JournalMode = SqliteJournalMode.Delete,
        };
        using var store = Open(options);
        AppendEvents(store, appended);
        SqliteRaw.PragmaText(new SqliteConnectionFactory(options), "PRAGMA journal_mode;").Should().Be("delete");

        var reclaim = store.Maintenance.Reclaim;

        reclaim.Should().NotThrow();
    }

    [Fact]
    public void R11b_Reclaim_returns_on_an_in_memory_store()
    {
        const int appended = 3;
        using var store = Open(new SqliteDatabaseOptions { DataSource = ":memory:" });
        AppendEvents(store, appended);

        var reclaim = store.Maintenance.Reclaim;

        reclaim.Should().NotThrow();
    }

    // The content the compare facts use: two full chunks of the decoder's output and 7 bytes more, so a compare reads
    // past a chunk boundary into a short last chunk. Each byte comes from a multiplicative hash of its index, so the
    // content does not compress to a run.
    private static byte[] CompareContent()
    {
        var content = new byte[(2 * CappedZstd.ChunkBytes) + 7];
        for (var i = 0; i < content.Length; i++)
            content[i] = (byte)((uint)i * 2654435761u >> 24);
        return content;
    }

    // One zstd frame of content at the given level, read back from position 0.
    private static MemoryStream Compressed(byte[] content, int level = FastLevel)
    {
        var output = new MemoryStream();
        using (var compression = new CompressionStream(output, level, leaveOpen: true))
            compression.Write(content);
        output.Position = 0;
        return output;
    }

    [Fact]
    public void R12a_Two_streams_of_the_same_content_have_the_same_content()
    {
        var content = CompareContent();
        using var first = Compressed(content);
        using var second = Compressed(content);

        CappedZstd.HasSameContent(first, second, CompareSubject).Should().BeTrue();
    }

    [Fact]
    public void R12b_A_stream_one_byte_longer_does_not_have_the_same_content()
    {
        var content = CompareContent();
        using var first = Compressed(content);
        using var second = Compressed([.. content, 0x5A]);

        CappedZstd.HasSameContent(first, second, CompareSubject).Should().BeFalse();
    }

    [Fact]
    public void R12c_A_stream_one_byte_shorter_does_not_have_the_same_content()
    {
        var content = CompareContent();
        using var first = Compressed(content);
        using var second = Compressed(content[..^1]);

        CappedZstd.HasSameContent(first, second, CompareSubject).Should().BeFalse();
    }

    [Fact]
    public void R12d_The_same_content_at_two_compression_levels_has_the_same_content()
    {
        var content = CompareContent();
        using var first = Compressed(content, FastLevel);
        using var second = Compressed(content, StrongLevel);

        CappedZstd.HasSameContent(first, second, CompareSubject).Should().BeTrue();
    }

    [Fact]
    public void R12e_A_stream_with_one_byte_changed_in_its_second_chunk_does_not_have_the_same_content()
    {
        var content = CompareContent();
        var changed = content.ToArray();
        changed[CappedZstd.ChunkBytes + 3] ^= 0xFF;
        using var first = Compressed(content);
        using var second = Compressed(changed);

        CappedZstd.HasSameContent(first, second, CompareSubject).Should().BeFalse();
    }

    [Fact]
    public void R12f_A_stream_that_is_not_zstd_is_a_decode_error()
    {
        using var junk = new MemoryStream([.. Enumerable.Repeat((byte)0xA5, 64)]);
        using var content = Compressed(CompareContent());

        var compare = () => CappedZstd.HasSameContent(junk, content, CompareSubject);

        compare.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void R13_Reclaim_after_a_shred_returns_while_a_reader_holds_only_an_attached_databases_wal()
    {
        using var path = new TempDbPath();
        using var auxPath = new TempDbPath();
        var aux = new SqliteConnectionStringBuilder { DataSource = auxPath.DbFile, Pooling = false }.ToString();

        // A second database in WAL mode whose -wal keeps uncopied frames: no automatic checkpoint, and a writer that stays
        // open so its last close does not checkpoint the -wal away.
        using var auxWriter = new SqliteConnection(aux);
        auxWriter.Open();
        // Switches the database to WAL, stops automatic checkpoints, and writes the first frames.
        ExecuteOn(auxWriter, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; CREATE TABLE notes (n INTEGER); INSERT INTO notes VALUES (1);");

        // A reader that holds a snapshot of the attached database only, and a later commit, so its -wal cannot be reset.
        using var auxReader = new SqliteConnection(aux);
        auxReader.Open();
        using var auxSnapshot = auxReader.BeginTransaction(deferred: true);
        using (var read = auxReader.CreateCommand())
        {
            read.Transaction = auxSnapshot;
            // The row count of the attached table: the read that starts the snapshot.
            read.CommandText = "SELECT COUNT(*) FROM notes;";
            read.ExecuteScalar();
        }

        // Writes one more row after the reader's snapshot.
        ExecuteOn(auxWriter, "INSERT INTO notes VALUES (2);");
        WalLength(auxPath.DbFile).Should().BePositive("the attached database's -wal holds frames its reader pins");

        var options = new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            BusyTimeoutMs = 0,
            OnConnectionOpened = connection => Attach(connection, auxPath.DbFile),
        };
        using var store = Open(options, new InMemoryKeyProvider());
        store.Append(Note("victim", """{"ssn":"123-45-6789"}"""));
        store.Maintenance.ShredStreamKey("victim");

        var reclaim = store.Maintenance.Reclaim;

        reclaim.Should().NotThrow("no connection holds a read on the store's own database");
        WalLength(path.DbFile).Should().Be(0);
    }

    [Fact]
    public void R14_The_reclaim_refusal_for_a_file_uri_data_source_does_not_show_its_query()
    {
        const int appended = 3;
        // A made-up URI parameter, which SQLite ignores; it stands for a query a message must not repeat.
        const string marker = "MARKER-NOT-A-SECRET";
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions
        {
            DataSource = "file:" + path.DbFile.Replace('\\', '/') + "?note=" + marker,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            BusyTimeoutMs = 0,
        };
        using var store = Open(options);
        AppendEvents(store, appended);
        using var reader = HeldReader.Begin(options);

        var reclaim = store.Maintenance.Reclaim;

        reclaim.Should().Throw<StoreBusyException>("another connection holds a read on the write-ahead log")
            .Which.Message.Should().Contain("run Reclaim again").And.NotContain(marker);
    }

    [Fact]
    public void R15_An_archive_requested_past_the_head_reports_the_highest_event_it_holds_so_a_truncation_by_it_keeps_later_events()
    {
        const int head = 5;
        const int requestedTo = 10;
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        AppendEvents(fixture.Store, head);

        var result = fixture.Store.Maintenance.ArchiveSegment(1, requestedTo);

        result.ToSequence.Should().Be(SegmentArchive.Read(result.Path)[^1].Sequence, "the archive holds events up to the head only");
        AppendEvents(fixture.Store, requestedTo - head, firstN: head + 1);
        fixture.Store.Maintenance.TruncateBelow(result.ToSequence + 1, result.ToSequence);
        fixture.Store.ReadFrom(0).Select(e => e.Sequence).Should().Equal(
            Enumerable.Range(head + 1, requestedTo - head).Select(n => (long)n), "the events appended after the archive are not in it");
    }

    [Fact]
    public void R16_An_archive_from_the_lowest_long_either_refuses_the_bound_or_holds_every_event()
    {
        const int appended = 4;
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        AppendEvents(fixture.Store, appended);
        var path = ArchivePath(fixture.DbFile, long.MinValue, appended);
        ArchiveResult? result = null;

        var refusal = Record.Exception(() => { result = fixture.Store.Maintenance.ArchiveSegment(long.MinValue, appended); });

        if (refusal is null)
        {
            result!.EventCount.Should().Be(appended, "an archive from the lowest bound holds every event of the log");
            SegmentArchive.Read(result.Path).Should().HaveCount(appended);
        }
        else
        {
            refusal.Should().BeOfType<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("fromSequence");
            File.Exists(path).Should().BeFalse("a refused bound publishes no archive");
        }
    }

    private static void ExecuteOn(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    // Attaches the database at auxFile to the connection under the schema name "aux".
    private static void Attach(SqliteConnection connection, string auxFile)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "ATTACH DATABASE $file AS aux;";
        command.Parameters.AddWithValue("$file", auxFile);
        command.ExecuteNonQuery();
    }

    // Token B: Reclaim could not truncate the write-ahead log of the store at dataSource.
    private static void ShouldBeTheBlockedCheckpoint(Action reclaim, string dataSource)
    {
        var busy = reclaim.Should().Throw<StoreBusyException>("another connection holds a read on the write-ahead log").Which;
        busy.Message.Should().Contain("Reclaim").And.Contain(dataSource).And.Contain(nameof(SqliteDatabaseOptions.BusyTimeoutMs))
            .And.Contain("run Reclaim again");
        busy.InnerException.Should().BeOfType<SqliteException>().Which.SqliteErrorCode.Should().Be(SqliteBusy);
    }

    // Gives an existing file a second name: CreateHardLinkW on Windows, ln(1) elsewhere.
    private static void CreateHardLink(string link, string existing)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!CreateHardLinkW(link, existing, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), $"CreateHardLinkW('{link}', '{existing}') failed");
            return;
        }

        var start = new ProcessStartInfo("ln") { RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(existing);
        start.ArgumentList.Add(link);
        using var ln = Process.Start(start) ?? throw new InvalidOperationException("could not start ln");
        var error = ln.StandardError.ReadToEnd();
        ln.WaitForExit();
        if (ln.ExitCode != 0)
            throw new InvalidOperationException($"ln '{existing}' '{link}' exited {ln.ExitCode}: {error}");
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLinkW(string fileName, string existingFileName, IntPtr securityAttributes);

    // A second connection to the store's file that holds an open read transaction: BEGIN takes no lock, and the one
    // read through it starts the snapshot that the transaction keeps until it is disposed.
    private sealed class HeldReader : IDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly SqliteTransaction _transaction;

        private HeldReader(SqliteConnection connection, SqliteTransaction transaction)
        {
            _connection = connection;
            _transaction = transaction;
        }

        public static HeldReader Begin(SqliteDatabaseOptions options)
        {
            var connection = new SqliteConnectionFactory(options).Open();
            try
            {
                var transaction = connection.BeginTransaction(deferred: true);
                using var read = connection.CreateCommand();
                read.Transaction = transaction;
                // The row count of the event table: the read that starts the snapshot.
                read.CommandText = "SELECT COUNT(*) FROM events;";
                read.ExecuteScalar();
                return new HeldReader(connection, transaction);
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            _transaction.Dispose();
            _connection.Dispose();
        }
    }
}
