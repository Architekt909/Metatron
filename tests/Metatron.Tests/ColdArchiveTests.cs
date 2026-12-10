using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Cold-archive segment export / import (Metatron ADR-0007): a contiguous range exports to a compressed
/// NDJSON file beside the database, re-reads to the same events, and composes with truncation ("archive then
/// drop") while the boxed-up history stays readable from the archive.
/// </summary>
public sealed class ColdArchiveTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int n) => new()
    {
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
    };

    [Fact]
    public void Archived_segment_round_trips_through_read()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        foreach (var n in new[] { 3, 5, 7, 11, 13, 17 })
            fixture.Store.Append(Data(n));
        var expected = fixture.Store.ReadFrom(0).Take(4).ToList();

        var result = fixture.Store.Maintenance.ArchiveSegment(1, 4);

        result.EventCount.Should().Be(4);
        result.FromSequence.Should().Be(1);
        result.ToSequence.Should().Be(4);
        File.Exists(result.Path).Should().BeTrue();

        var read = SegmentArchive.Read(result.Path);
        read.Should().BeEquivalentTo(expected, o => o.WithStrictOrdering());
    }

    [Fact]
    public void Archive_then_truncate_drops_the_prefix_but_keeps_it_in_the_archive()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        foreach (var n in new[] { 3, 5, 7, 11, 13, 17 })
            fixture.Store.Append(Data(n));

        var archive = fixture.Store.Maintenance.ArchiveSegment(1, 4);
        fixture.Store.Maintenance.TruncateBelow(keepFromSequence: 5, coveredThroughSequence: 4);

        fixture.Store.ReadFrom(0).Select(e => e.Sequence).Should().Equal([5L, 6L], "the live log is trimmed");
        SegmentArchive.Read(archive.Path).Select(e => e.Sequence).Should().Equal(1, 2, 3, 4); // history preserved
        archive.FileBytes.Should().BePositive().And.Be(new FileInfo(archive.Path).Length, "it is the segment file's size on disk");
    }

    [Fact]
    public void Archived_compressed_payloads_are_restored_in_the_segment()
    {
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator(), codec: new ZstdPayloadCodec());
        var big = $$"""{"text":"{{new string('a', 5000)}}"}""";
        fixture.Store.Append(new EventData { StreamId = "s", Kind = "k", Payload = big, SchemaVersion = 1 });

        var archive = fixture.Store.Maintenance.ArchiveSegment(1, 1);

        // The archive holds decoded payloads (it serializes envelopes, not raw cells), so it reads back plainly.
        SegmentArchive.Read(archive.Path).Single().Payload.Should().Be(big);
    }

    [Fact]
    public void Archiving_an_encrypted_store_refuses_plaintext_export_unless_acknowledged()
    {
        // An encrypted store: the export would DECODE these events and drop a readable sidecar — the footgun.
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new InMemoryKeyProvider());
        fixture.Store.Append(Data(1));
        fixture.Store.Append(Data(2));

        // Silent plaintext export is refused: encrypted store, no acknowledgement.
        var unguarded = () => fixture.Store.Maintenance.ArchiveSegment(1, 2);
        unguarded.Should().Throw<InvalidOperationException>()
            .WithMessage("*PLAINTEXT*", "turning encrypted-at-rest data into a readable file must be loud, not silent");

        // With the explicit acknowledgement it proceeds and produces the same archive as before — only the
        // silence is gone, the output is unchanged.
        var archive = fixture.Store.Maintenance.ArchiveSegment(1, 2, allowPlaintextExport: true);
        archive.EventCount.Should().Be(2);
        SegmentArchive.Read(archive.Path).Select(e => e.Sequence).Should().Equal(1, 2);
    }

    [Fact]
    public void Archiving_a_password_encrypted_store_refuses_plaintext_export_unless_acknowledged()
    {
        // Only the database file is encrypted (a Password, no payload encryption). The archive still decodes every
        // event into a readable sidecar beside the encrypted file, so it must be acknowledged just the same; the
        // inspector's `export` already refuses this case, and the two must agree.
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator(), password: "archive-test-pw");
        fixture.Store.Append(Data(1));

        var unguarded = () => fixture.Store.Maintenance.ArchiveSegment(1, 1);
        unguarded.Should().Throw<InvalidOperationException>()
            .WithMessage("*PLAINTEXT*", "a password-encrypted file turned into a readable archive must be loud, not silent");
        File.Exists(SegmentArchive.PathFor(fixture.DbFile, 1, 1)).Should().BeFalse("a refused archive writes nothing");

        var archive = fixture.Store.Maintenance.ArchiveSegment(1, 1, allowPlaintextExport: true);
        archive.EventCount.Should().Be(1);
    }

    [Fact]
    public void Archiving_an_unencrypted_store_needs_no_acknowledgement()
    {
        // No payload encryption configured -> no plaintext footgun -> the default call just works.
        using var fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        fixture.Store.Append(Data(1));

        var archive = fixture.Store.Maintenance.ArchiveSegment(1, 1);
        archive.EventCount.Should().Be(1);
    }
}
