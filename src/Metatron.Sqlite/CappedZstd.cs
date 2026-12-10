using System.Globalization;
using ZstdSharp;

namespace Metatron.Sqlite;

// Decompresses a zstd stream while counting the bytes it actually produces, and refuses the first byte past a cap.
// A frame's own size field cannot be trusted for this: a frame written by a stream (an archive segment) carries no size,
// and what zstd then reports is an estimate that overshoots the real size by a third or more, while a damaged or hostile
// frame can claim any size it likes. Counting real output is the one measure that agrees with a writer that counts what
// it writes, and memory grows only with bytes that really decompress.
internal static class CappedZstd
{
    // Output is read in chunks of this size; it bounds the working buffer, not the result.
    internal const int ChunkBytes = 81_920;

    internal static byte[] Decompress(Stream compressed, long maxLength, string subject)
    {
        using var output = new MemoryStream();
        var chunk = new byte[ChunkBytes];
        try
        {
            using var decompression = new DecompressionStream(compressed, leaveOpen: true);
            int read;
            while ((read = decompression.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (output.Length + read > maxLength)
                    throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture,
                        $"{subject} decompresses to more than the {maxLength:N0}-byte maximum; the data is corrupt or was altered."));
                output.Write(chunk, 0, read);
            }
        }
        catch (Exception ex) when (ex is ZstdException or EndOfStreamException)
        {
            // A corrupt frame surfaces from ZstdSharp as its own exception type, and a truncated one as an early end of
            // stream; both are translated so the library boundary shows a standard corruption signal.
            throw new InvalidDataException($"{subject} could not be decompressed: the data is corrupt or truncated.", ex);
        }

        return output.ToArray();
    }

    // True when the two zstd streams decode to the same bytes. Both are decoded side by side one chunk at a time, and the
    // compare stops at the first chunk that differs in length or content, so memory is two chunks and two decoder windows
    // whatever either stream decodes to. ReadAtLeast fills a whole chunk unless the stream ends, so two equal streams
    // give equal chunk boundaries; the first empty read of both is their common end.
    internal static bool HasSameContent(Stream first, Stream second, string subject)
    {
        var firstChunk = new byte[ChunkBytes];
        var secondChunk = new byte[ChunkBytes];
        try
        {
            using var firstDecoded = new DecompressionStream(first, leaveOpen: true);
            using var secondDecoded = new DecompressionStream(second, leaveOpen: true);
            while (true)
            {
                var firstRead = firstDecoded.ReadAtLeast(firstChunk, ChunkBytes, throwOnEndOfStream: false);
                var secondRead = secondDecoded.ReadAtLeast(secondChunk, ChunkBytes, throwOnEndOfStream: false);
                if (firstRead != secondRead || !firstChunk.AsSpan(0, firstRead).SequenceEqual(secondChunk.AsSpan(0, secondRead)))
                    return false;
                if (firstRead == 0)
                    return true;
            }
        }
        catch (Exception ex) when (ex is ZstdException or EndOfStreamException)
        {
            // The same translation as Decompress: a corrupt or truncated frame in either stream is a corruption signal.
            throw new InvalidDataException($"{subject} could not be decompressed: the data is corrupt or truncated.", ex);
        }
    }
}
