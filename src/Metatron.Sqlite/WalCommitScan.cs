using System.Buffers.Binary;

namespace Metatron.Sqlite;

// Reads a write-ahead log's frame headers from its bytes alone (SQLite's file format, "The WAL File Format"), to find where
// the last commit the log holds ends. It computes no checksum: SQLite's own recovery does that when it opens the log, and
// the restore compares where SQLite stopped with where this scan says the last commit ends.
//
// The layout. A 32-byte header: magic (bytes 0-3, 0x377f0682 or 0x377f0683, big-endian), format version (4-7), page size
// (8-11, big-endian, stored as the byte count itself), checkpoint sequence (12-15), salt-1 (16-19), salt-2 (20-23),
// checksum-1 and -2 (24-31). Then frames, each a 24-byte header and one page: page number (0-3), commit size (4-7: the database size in pages after
// the commit, non-zero only on a transaction's last frame), salt-1 (8-11), salt-2 (12-15), checksum-1 (16-19), checksum-2
// (20-23). A frame belongs to the log only when its salts equal the header's; a frame left from before a checkpoint reset
// carries the old salts. A rolled-back transaction's frames carry commit size 0.
internal static class WalCommitScan
{
    /// <summary>The bytes of a write-ahead log's header.</summary>
    internal const int HeaderBytes = 32;

    /// <summary>The bytes of the header before each frame's page.</summary>
    internal const int FrameHeaderBytes = 24;

    private const uint MagicLittleEndianChecksums = 0x377f0682;
    private const uint MagicBigEndianChecksums = 0x377f0683;

    // The byte offset where the log's last commit frame ends: the end of the last whole frame whose salts equal the
    // header's and whose commit size is non-zero. 0 for an empty log, or one that holds no commit. Null when `wal` holds
    // bytes but no header SQLite would read (shorter than a header, a wrong magic, or a page size SQLite does not allow),
    // or when it holds frames and none carries the header's salts: either is a damaged log. Linear in the log's length.
    //
    // Residual: damage to the salt bytes or the commit size of the final commit frame alone makes that frame look like a
    // leftover or a frame inside a transaction, so the scan ends at the commit before it, and the one commit is lost
    // without a refusal.
    internal static long? LastCommitEnd(ReadOnlySpan<byte> wal)
    {
        if (wal.IsEmpty)
            return 0;
        if (ReadHeaderPageSize(wal) is not { } pageSize)
            return null;

        var salts = HeaderSalts(wal);
        var frameBytes = FrameHeaderBytes + pageSize;
        var frameCount = (wal.Length - HeaderBytes) / frameBytes;
        long lastCommitEnd = 0;
        var anyFrameMatches = false;
        for (var i = 0; i < frameCount; i++)
        {
            var frameStart = HeaderBytes + ((long)i * frameBytes);
            var frameHeader = wal.Slice((int)frameStart, FrameHeaderBytes);
            if (!SaltsMatch(frameHeader, salts))
                continue;

            anyFrameMatches = true;
            if (IsCommit(frameHeader))
                lastCommitEnd = frameStart + frameBytes;
        }

        return frameCount > 0 && !anyFrameMatches ? null : lastCommitEnd;
    }

    // The page size a WAL header holds, when it is a header SQLite would read: at least HeaderBytes long, a magic of
    // 0x377f0682 or 0x377f0683, and a page size that is a power of two from 512 to 65536, the range SQLite's WAL
    // recovery accepts (wal.c, walIndexRecover). Unlike the database header, the WAL header stores 65536 as itself.
    // Null for any other header.
    internal static int? ReadHeaderPageSize(ReadOnlySpan<byte> header)
    {
        if (header.Length < HeaderBytes)
            return null;

        var magic = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (magic is not (MagicLittleEndianChecksums or MagicBigEndianChecksums))
            return null;

        var pageSize = BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
        return pageSize is >= 512 and <= 65536 && (pageSize & (pageSize - 1)) == 0 ? (int)pageSize : null;
    }

    // A WAL header's two salts (its bytes 16-23, salt-1 then salt-2, each big-endian), which SQLite changes at each
    // reset. The caller makes sure the header is at least HeaderBytes long.
    internal static ReadOnlySpan<byte> HeaderSalts(ReadOnlySpan<byte> header) => header.Slice(16, 8);

    // True when a frame header's salts (its bytes 8-15) equal the log header's (HeaderSalts, given as `headerSalts`),
    // compared as bytes: the frame was written since the log's last reset.
    internal static bool SaltsMatch(ReadOnlySpan<byte> frameHeader, ReadOnlySpan<byte> headerSalts) =>
        frameHeader.Slice(8, 8).SequenceEqual(headerSalts);

    // True when a frame header's commit size (its bytes 4-7, big-endian) is non-zero: the frame is the last one of a
    // committed transaction.
    internal static bool IsCommit(ReadOnlySpan<byte> frameHeader) =>
        BinaryPrimitives.ReadUInt32BigEndian(frameHeader[4..]) != 0;
}
