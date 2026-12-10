using System.Globalization;
using ZstdSharp;

namespace Metatron.Sqlite;

/// <summary>
/// A zstd (Zstandard) <see cref="IPayloadCodec"/> for transparent payload compression at rest (Metatron
/// ADR-0007). Backed by ZstdSharp.Port (a pure-managed zstd implementation). Typical JSON payloads shrink
/// ~5–10×. The codec is pure bytes-in/bytes-out; the store compresses the payload value before SQLite's
/// page-level encryption, since compressing ciphertext would not shrink it.
/// </summary>
/// <remarks>
/// Thread-safety (ADR-0051): a single ZstdSharp <c>Compressor</c>/<c>Decompressor</c> instance is not safe to
/// use from two threads at once (it carries per-operation state), but distinct instances are fully independent
/// — the library has no shared mutable static state. So instead of one process-wide lock serializing every
/// encode and decode (which collapsed concurrent reads to single-threaded across all stores), this pools one
/// instance per thread: each thread compresses/decompresses on its own confined instances with no lock, so
/// concurrent readers on different threads never block each other.
/// <para>
/// The async append path (a LongRunning task per operation, ADR-0058) runs each call on a fresh thread, so the
/// thread-static instances are cold there and the per-thread pool buys it nothing: constructing a
/// <c>Compressor</c> costs ~0.1–0.3 µs, noise against an async append's real cost (a SQLite transaction, fsync
/// and at-rest encryption — hundreds of µs to milliseconds).
/// </para>
/// </remarks>
public sealed class ZstdPayloadCodec : IPayloadCodec
{
    // The compression slot, marker 1 (ADR-0007, PayloadCodecMarker). A published marker is a forever compatibility
    // contract: old compressed rows must always decode to the same bytes.
    private const byte ZstdCodecId = PayloadCodecMarker.Zstd;

    // zstd levels run ~1–22; 3 is the speed/ratio sweet spot for hot-path event appends.
    private const int DefaultLevel = 3;

    /// <summary>
    /// The largest payload, in bytes, this codec compresses or restores: 1,000,000,000, SQLite's maximum value
    /// length (<c>SQLITE_MAX_LENGTH</c>) in the pinned build. A compressed payload therefore never restores to more
    /// than an uncompressed one could hold. Decoding counts the bytes a frame really produces once it declares more
    /// than a small bound, so a damaged or hostile row that claims a gigabyte but holds a few bytes costs a few bytes.
    /// </summary>
    public const int MaxPayloadLength = 1_000_000_000;

    // Frames declaring at most this much (16 MiB) are decoded in one call; larger ones by streaming. See Decode.
    private const int DirectDecodeBytes = 16 * 1024 * 1024;

    // One Decompressor per thread, reused across calls. Decompression is level-independent, so a single
    // thread-static instance serves every ZstdPayloadCodec on that thread. Confined to the owning thread, so no
    // lock is needed; it lives for the thread's lifetime (a small, bounded per-thread cost, the standard pattern
    // for thread-confined codec state). Lazily created on first decode on each thread.
    [ThreadStatic]
    private static Decompressor? _threadDecompressor;

    // One Compressor per thread, plus the level it was built for: compression IS level-specific, so if a codec
    // at a different level runs on the same thread the instance is rebuilt. Confined to the owning thread.
    [ThreadStatic]
    private static Compressor? _threadCompressor;
    [ThreadStatic]
    private static int _threadCompressorLevel;

    private readonly int _level;

    /// <summary>
    /// Creates the codec at <paramref name="compressionLevel"/> (the default 3 is the speed/ratio sweet spot for
    /// hot-path event appends). Any value is accepted: zstd clamps a level outside its supported range
    /// (<see cref="Compressor.MinCompressionLevel"/> to <see cref="Compressor.MaxCompressionLevel"/>) to the
    /// nearest bound, and treats 0 as its default level. The level only affects how payloads are compressed;
    /// decoding never depends on it.
    /// </summary>
    public ZstdPayloadCodec(int compressionLevel = DefaultLevel) => _level = compressionLevel;

    /// <inheritdoc/>
    public byte CodecId => ZstdCodecId;

    /// <inheritdoc/>
    /// <exception cref="ArgumentException"><paramref name="plaintext"/> is longer than <see cref="MaxPayloadLength"/>.</exception>
    public byte[] Encode(ReadOnlySpan<byte> plaintext)
    {
        // Refuse on the way in what Decode would refuse on the way out, so the codec never stores a row it cannot
        // read back. An uncompressed payload this long is refused by SQLite itself (SQLITE_TOOBIG).
        if (plaintext.Length > MaxPayloadLength)
            throw new ArgumentException(
                string.Create(CultureInfo.InvariantCulture, $"A payload of {plaintext.Length:N0} bytes is longer than the ")
                    + string.Create(CultureInfo.InvariantCulture, $"{MaxPayloadLength:N0}-byte maximum a stored payload can hold."),
                nameof(plaintext));

        // Reuse this thread's Compressor; rebuild it only if a codec at a different level last ran here. No lock:
        // the instance is thread-confined, and distinct per-thread instances are independent (see remarks).
        if (_threadCompressor is null || _threadCompressorLevel != _level)
        {
            _threadCompressor?.Dispose();
            _threadCompressor = new Compressor(_level);
            _threadCompressorLevel = _level;
        }

        return _threadCompressor.Wrap(plaintext).ToArray();
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidDataException">The stored bytes are corrupt or truncated, or they decompress to more
    /// than <see cref="MaxPayloadLength"/> bytes.</exception>
    public byte[] Decode(ReadOnlySpan<byte> encoded)
    {
        // The size a frame declares decides the path. A payload the store wrote declares its exact size, and almost all
        // are small, so up to DirectDecodeBytes the frame is decoded in one call into a buffer of that size: at worst a
        // frame that lies costs that much. Above it the frame is decoded by streaming with a running count of the bytes
        // really produced, so memory follows real output and a frame that declares a gigabyte but holds a few bytes
        // costs a few bytes. Either way nothing past MaxPayloadLength is produced.
        try
        {
            var declared = Decompressor.GetDecompressedSize(encoded);
            if (declared > DirectDecodeBytes)
            {
                using var compressed = new MemoryStream(encoded.ToArray(), writable: false);
                return CappedZstd.Decompress(compressed, MaxPayloadLength, "a compressed payload");
            }

            // Reuse this thread's Decompressor (level-independent). No lock: thread-confined, independent per thread.
            _threadDecompressor ??= new Decompressor();
            return _threadDecompressor.Unwrap(encoded, DirectDecodeBytes).ToArray();
        }
        catch (ZstdException ex)
        {
            // A corrupt, truncated or oversized frame (disk rot, a torn write, a damaged replica, a hostile edit)
            // surfaces from ZstdSharp as a raw vendor ZstdException. Translate it into a typed corruption signal:
            // the inspector's verify/inspect/export treat InvalidDataException as corruption (a clean message and the
            // corrupt exit code), and the store's read path surfaces a standard type, never the ZstdSharp one.
            throw new InvalidDataException(
                "a compressed payload could not be decompressed: the stored bytes are corrupt or truncated.", ex);
        }
    }
}
