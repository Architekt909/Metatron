namespace Metatron.Tests.Fakes;

/// <summary>Hand-built zstd frames for damage tests, so a test never has to allocate what a frame claims.</summary>
internal static class ZstdFrames
{
    /// <summary>
    /// A few bytes of zstd frame whose header declares <paramref name="declaredLength"/> bytes of content, followed by
    /// one run-length block of a single byte. A decoder that trusts the header allocates the declared length; one
    /// that checks it against a cap refuses before decoding a block.
    /// </summary>
    internal static byte[] DeclaringContentSize(ulong declaredLength)
    {
        // Frame layout (RFC 8878 §3.1.1): magic number 0xFD2FB528 little-endian; frame header descriptor 0xC0 (an
        // 8-byte Frame_Content_Size field, no single-segment flag, no checksum, no dictionary); a window descriptor;
        // the 8-byte content size, little-endian.
        byte[] header = [0x28, 0xB5, 0x2F, 0xFD, 0xC0, 0x38];
        var contentSize = BitConverter.GetBytes(declaredLength);
        if (!BitConverter.IsLittleEndian)
            Array.Reverse(contentSize);

        // One block (RFC 8878 §3.1.1.2): a 3-byte little-endian header of Last_Block (bit 0), Block_Type 1 = RLE
        // (bits 1-2) and Block_Size (bits 3-23), then the single byte an RLE block repeats.
        const int lastBlock = 1;
        const int rleBlockType = 1 << 1;
        const int repeatCount = 1;
        var blockHeader = lastBlock | rleBlockType | (repeatCount << 3);
        byte[] block = [(byte)blockHeader, (byte)(blockHeader >> 8), (byte)(blockHeader >> 16), (byte)'a'];

        return [.. header, .. contentSize, .. block];
    }
}
