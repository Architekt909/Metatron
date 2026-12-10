using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace Metatron.Sqlite;

// A write-ahead log's salt pair (its header bytes 16-19 and 20-23, big-endian). SQLite changes them each time it starts
// the log again from its first frame (a reset), so two equal pairs name the same run of the log.
internal readonly record struct WalSalts(uint Salt1, uint Salt2);

// Where a replication generation's shipped -wal bytes end, and the salts of the log they were read from. Offset 0 with no
// salts is a generation that has shipped no frames yet; a generation that has, holds the salts of its first shipped bytes.
internal readonly record struct WalCursor(long Offset, WalSalts? Salts)
{
    // A generation that has shipped no frames.
    internal static WalCursor Start { get; } = new(0, null);
}

// A head sequence and a -wal tail read in one write-gate hold, the head first, so the tail's bytes cover every event up
// to the head.
internal sealed record WalCapture(long HeadSequence, WalTail Tail);

// The committed -wal bytes past a cursor (Bytes), the salts of the log's header (null when the header is not one SQLite
// would read), and whether the cursor no longer indexes this file (Broken: the file is shorter than the offset, its
// header no longer carries the salts the cursor's bytes were read under, or the file ended inside bytes its length
// promised, so it changed under the read). A Broken tail holds no bytes.
internal sealed record WalTail(byte[] Bytes, WalSalts? Salts, bool Broken)
{
    // Reads the tail of the -wal at `walPath` past `cursor`, through one handle (ADR-0071), using WalCommitScan's format
    // rules. It reads the 32-byte header, then frame headers only (24 bytes each) from the cursor on, stopping at the
    // first frame that runs past the file's end or whose salts differ from the header's: nothing past such a frame
    // belongs to this run of the log, whatever its own commit field says (a reset leaves the older run's frames behind
    // the new one at the same length). The tail ends after the last commit frame before that stop, so the frames of a
    // transaction that rolled back after spilling into the log (commit size 0) are never part of it. Then it reads the
    // bytes from the cursor to that end: from offset 0 they start with the header. Linear in the frames past the cursor;
    // only their headers are read before that. A missing file reads as an empty log; any other failure to open or read
    // the file throws to the caller.
    // afterHeaderReadForTests is a test seam, null in production: it runs after the header read, before the frame reads.
    internal static WalTail Read(string walPath, WalCursor cursor, Action? afterHeaderReadForTests = null)
    {
        var broken = new WalTail([], null, Broken: true);
        SafeFileHandle handle;
        try
        {
            // FileShare.ReadWrite: SQLite holds its own handle on the -wal open for writing.
            handle = File.OpenHandle(walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }
        catch (FileNotFoundException)
        {
            // No -wal is an empty log: nothing to ship from the start, and shorter than any bound cursor's offset.
            return cursor.Offset > 0 ? broken : new WalTail([], null, Broken: false);
        }

        using (handle)
        {
            var length = RandomAccess.GetLength(handle);
            if (length < cursor.Offset)
                return broken;

            // Every read below stays inside `length`, so one that ends early means the file shrank under the read (another
            // connection checkpointed and truncated it): Broken, never an empty tail the pump would take as "nothing new".
            Span<byte> header = stackalloc byte[WalCommitScan.HeaderBytes];
            if (length >= WalCommitScan.HeaderBytes && !ReadFully(handle, header, 0))
                return broken;
            if (length < WalCommitScan.HeaderBytes || WalCommitScan.ReadHeaderPageSize(header) is not { } pageSize)
            {
                // Not a header SQLite would read: no frames to ship yet, unless this generation already shipped some.
                return cursor.Salts is null ? new WalTail([], null, Broken: false) : broken;
            }

            var headerSalts = WalCommitScan.HeaderSalts(header);
            var salts = new WalSalts(
                BinaryPrimitives.ReadUInt32BigEndian(headerSalts), BinaryPrimitives.ReadUInt32BigEndian(headerSalts[4..]));
            if (cursor.Salts is { } bound && bound != salts)
                return broken; // the log was reset since this generation's bytes were read

            afterHeaderReadForTests?.Invoke();

            // The scan. Invariant: committedEnd is the end of the last commit frame seen, or the cursor's offset, which a
            // bound cursor only ever holds at a commit frame's end. Each step reads one frame header.
            long frameBytes = WalCommitScan.FrameHeaderBytes + pageSize;
            var committedEnd = cursor.Offset;
            Span<byte> frameHeader = stackalloc byte[WalCommitScan.FrameHeaderBytes];
            for (var frameStart = Math.Max(cursor.Offset, WalCommitScan.HeaderBytes);
                 frameStart + frameBytes <= length;
                 frameStart += frameBytes)
            {
                if (!ReadFully(handle, frameHeader, frameStart))
                    return broken;
                if (!WalCommitScan.SaltsMatch(frameHeader, headerSalts))
                    break;
                if (WalCommitScan.IsCommit(frameHeader))
                    committedEnd = frameStart + frameBytes;
            }

            if (committedEnd <= cursor.Offset)
                return new WalTail([], salts, Broken: false);

            var bytes = new byte[committedEnd - cursor.Offset];
            return ReadFully(handle, bytes, cursor.Offset) ? new WalTail(bytes, salts, Broken: false) : broken;
        }

        // Fills `buffer` from `offset`, reading again after a short read; false when the file ends first.
        static bool ReadFully(SafeFileHandle file, Span<byte> buffer, long offset)
        {
            while (!buffer.IsEmpty)
            {
                var read = RandomAccess.Read(file, buffer, offset);
                if (read == 0)
                    return false;
                buffer = buffer[read..];
                offset += read;
            }

            return true;
        }
    }
}
