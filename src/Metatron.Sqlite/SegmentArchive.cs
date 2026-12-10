using System.Globalization;
using System.Text;
using Metatron.Trace;
using ZstdSharp;

namespace Metatron.Sqlite;

/// <summary>
/// The on-disk cold-archive segment format and its read-back path (Metatron ADR-0007). A segment is the
/// greppable NDJSON event dump (<see cref="NdjsonEventFormat"/>) of a contiguous sequence range, zstd-
/// compressed as a whole, written as <c>&lt;db&gt;.seg-&lt;from&gt;-&lt;to&gt;.ndjson.zst</c> beside the
/// database. Archives are read-only history: sequences are immutable global positions, so a segment is for
/// reading old events back, never for re-appending them into a live log.
/// </summary>
public static class SegmentArchive
{
    // Archives are written once and read rarely, so favor ratio over speed with a high zstd level.
    private const int ArchiveCompressionLevel = 19;

    /// <summary>
    /// The largest archive segment, in bytes of uncompressed NDJSON, that <see cref="Read(string)"/> restores:
    /// 1,000,000,000. <see cref="Read(string)"/> decodes a whole segment into one string, and .NET caps a string just under
    /// 2^30 characters, so the cap sits below that limit. Archiving a range whose NDJSON is longer fails and leaves
    /// no file; archive a smaller range instead.
    /// </summary>
    public const int MaxSegmentLength = 1_000_000_000;

    /// <summary>
    /// Reads and decompresses an archive segment file back into its events, in ascending order. The whole segment is
    /// held in memory while it is parsed.
    /// </summary>
    /// <exception cref="InvalidDataException">The file holds data that is not a complete zstd frame (it is corrupt or
    /// truncated), or it decompresses to more than <see cref="MaxSegmentLength"/> bytes. A 0-byte file, or one that holds
    /// only zstd skippable frames, reads back as no events without this exception.</exception>
    public static IReadOnlyList<EventEnvelope> Read(string path) => Read(path, MaxSegmentLength);

    // Read with its cap as a parameter only so a test can reach the limit without writing a gigabyte. The cap counts the
    // bytes that really decompress, the same measure the writer counts, so every segment the writer finishes reads back.
    internal static IReadOnlyList<EventEnvelope> Read(string path, long maxLength)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        byte[] ndjson;
        using (var file = File.OpenRead(path))
            ndjson = CappedZstd.Decompress(file, maxLength, "an archive segment");
        return NdjsonEventFormat.ReadAll(new StringReader(Encoding.UTF8.GetString(ndjson)));
    }

    // True when the file at archivePath is a zstd archive that decodes to exactly what candidate decodes to, with
    // archiveBytes set to the archive file's length. A file that does not start with the zstd frame magic, 0 bytes
    // included, is never the same: Read would give it back as no events, so a 0-byte file would otherwise pass for an
    // empty archive. The compare streams the archive and the candidate (CappedZstd.HasSameContent), so its memory does
    // not grow with the archive. An archive file that cannot be opened throws the open's own exception, and a frame that
    // cannot be decoded throws InvalidDataException.
    internal static bool HasSameContent(string archivePath, Stream candidate, out long archiveBytes)
    {
        using var archive = File.OpenRead(archivePath);
        archiveBytes = archive.Length;
        Span<byte> magic = stackalloc byte[ZstdFrameMagic.Length];
        if (archive.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false) != magic.Length || !magic.SequenceEqual(ZstdFrameMagic))
            return false;

        archive.Seek(0, SeekOrigin.Begin);
        return CappedZstd.HasSameContent(archive, candidate, "an archive segment");
    }

    // The zstd frame magic number 0xFD2FB528 as it appears on disk, little-endian (RFC 8878 section 3.1.1). Every archive
    // the writer finishes starts with it.
    private static ReadOnlySpan<byte> ZstdFrameMagic => [0x28, 0xB5, 0x2F, 0xFD];

    // The conventional archive path for a range, beside the database file. Kept here so the writer
    // (SqliteMaintenance) and any tooling agree on the naming.
    internal static string PathFor(string dataSource, long fromSequence, long toSequence)
        => $"{dataSource}.seg-{fromSequence}-{toSequence}.ndjson.zst";

    // A zstd-compressing write stream over <paramref name="target"/>, at the archive level. Writing the
    // segment through this keeps export memory bounded for arbitrarily large segments: it never buffers the
    // whole NDJSON in memory. It emits one standard zstd frame that Read(path) decompresses. leaveOpen: true
    // lets the caller own the target stream's lifetime (e.g. flush + measure the file before closing).
    // The uncompressed bytes are counted on the way in, and a write past maxLength fails, so the writer never
    // finishes a segment that Read would refuse. maxLength is a parameter only so a test can reach the limit
    // without writing a gigabyte.
    internal static Stream CompressTo(Stream target, long maxLength = MaxSegmentLength)
    {
        ArgumentNullException.ThrowIfNull(target);
        return new LengthLimitedWriteStream(new CompressionStream(target, ArchiveCompressionLevel, leaveOpen: true), maxLength);
    }


    // Counts the bytes written through it and refuses the first write that would pass the limit. After that one
    // refusal the archive has failed and its staging file is deleted by the caller, so later writes (a writer's
    // flush on dispose) are dropped rather than raising the same error a second time over the first.
    private sealed class LengthLimitedWriteStream(Stream inner, long maxLength) : Stream
    {
        private long _written;
        private bool _refused;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (_refused)
                return;

            if (_written + buffer.Length > maxLength)
            {
                _refused = true;
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
                    $"The archive segment would be longer than the {maxLength:N0}-byte maximum SegmentArchive.Read can restore. Archive a smaller range."));
            }

            _written += buffer.Length;
            inner.Write(buffer);
        }

        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
