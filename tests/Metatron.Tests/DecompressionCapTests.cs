using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// A compressed payload or archive segment whose size field claims far more than it holds fails as damaged data
/// without the read allocating what it claims: decoding counts the bytes that really come out. Before, a few
/// kilobytes of damaged or hostile row made a read allocate the claimed gigabytes and end the process out of memory.
/// </summary>
public sealed class DecompressionCapTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    // Far above either cap, and far more than a test host could allocate without noticing.
    private const ulong HostileDeclaredLength = 1_200_000_000;

    // Generous next to what a refused read really allocates (a few kilobytes), and a tiny fraction of the declared
    // length, so the assertion separates "refused before allocating" from "allocated, then failed".
    private const long AllocationCeilingBytes = 64L * 1024 * 1024;

    [Fact]
    public void A_stored_row_claiming_a_gigabyte_fails_as_damaged_data_without_allocating_it()
    {
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true };
        using (var store = new SqliteEventStore(new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(), new ZstdPayloadCodec()))
            store.Append(new EventData { StreamId = "s", Kind = "k.v1", Payload = $$"""{"text":"{{new string('a', 2000)}}"}""", SchemaVersion = 1 });

        var factory = new SqliteConnectionFactory(options);
        SqliteRaw.ReadPayloadCodec(factory, 1).Should().Be(1, "the setup needs a zstd-compressed row to replace");
        SqliteRaw.WritePayloadBlob(factory, 1, ZstdFrames.DeclaringContentSize(HostileDeclaredLength));

        using var reopened = new SqliteEventStore(new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(), new ZstdPayloadCodec());
        var before = GC.GetAllocatedBytesForCurrentThread();
        var read = () => reopened.ReadFrom();

        read.Should().Throw<InvalidDataException>().WithMessage("*could not be decompressed*");
        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(AllocationCeilingBytes);
    }

    [Fact]
    public void An_archive_segment_claiming_a_gigabyte_fails_as_damaged_data_without_allocating_it()
    {
        using var path = new TempDbPath();
        var segment = path.DbFile + ".seg-1-1.ndjson.zst";
        File.WriteAllBytes(segment, ZstdFrames.DeclaringContentSize(HostileDeclaredLength));

        var before = GC.GetAllocatedBytesForCurrentThread();
        var read = () => SegmentArchive.Read(segment);

        read.Should().Throw<InvalidDataException>().WithMessage("*could not be decompressed*");
        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(AllocationCeilingBytes);
    }

    [Fact]
    public void The_archive_writer_refuses_the_first_write_past_its_limit_and_stays_quiet_after_it()
    {
        using var target = new MemoryStream();
        var compress = SegmentArchive.CompressTo(target, maxLength: 10);

        compress.Write(new byte[10]); // exactly at the limit: accepted
        var overflow = () => compress.Write(new byte[1]);

        overflow.Should().Throw<InvalidOperationException>().WithMessage("*longer than the 10-byte maximum*Archive a smaller range*");
        // A StreamWriter flushes into the stream on dispose; that flush must not raise the error a second time and
        // hide the first.
        var laterWriteAndDispose = () =>
        {
            compress.Write(new byte[5]);
            compress.Dispose();
        };
        laterWriteAndDispose.Should().NotThrow();
    }

    [Fact]
    public void A_segment_the_writer_finishes_at_its_limit_reads_back_and_one_byte_less_is_refused()
    {
        // The writer counts the bytes it writes; the reader must count the bytes that really decompress. A cap on the
        // size zstd estimates for a streamed frame (which carries no size) overshoots the real size by a third or more,
        // so a segment the writer finished near the limit would be refused on read, after "archive then drop" had
        // already removed its events from the log.
        var envelope = new EventEnvelope
        {
            Id = "evt-1",
            Sequence = 1,
            OccurredAt = Origin,
            StreamId = "s",
            Kind = "k.v1",
            Payload = $$"""{"text":"{{new string('a', 4000)}}"}""",
            SchemaVersion = 1,
        };
        using var ndjson = new StringWriter();
        Metatron.Trace.NdjsonEventFormat.WriteAll(ndjson, [envelope]);
        var limit = System.Text.Encoding.UTF8.GetByteCount(ndjson.ToString());

        using var path = new TempDbPath();
        var segment = path.DbFile + ".seg-1-1.ndjson.zst";
        using (var file = File.Create(segment))
        using (var compress = SegmentArchive.CompressTo(file, maxLength: limit))
        using (var writer = new StreamWriter(compress, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            Metatron.Trace.NdjsonEventFormat.WriteAll(writer, [envelope]);

        SegmentArchive.Read(segment, maxLength: limit).Single().Payload.Should().Be(envelope.Payload);
        var oneLess = () => SegmentArchive.Read(segment, maxLength: limit - 1);
        oneLess.Should().Throw<InvalidDataException>().WithMessage("*decompresses to more than*");
    }
}
