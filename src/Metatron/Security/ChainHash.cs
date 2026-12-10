using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace Metatron.Security;

/// <summary>
/// The tamper-evident chain computation (Metatron ADR-0017): each event's chain hash is a digest over
/// (the previous event's chain hash + the canonical encoding of this event's stored row). Keyed mode
/// uses HMAC-SHA256 under an <see cref="IKeyProvider"/>-held key — tampering is detectable by anyone
/// holding the key and unforgeable by anyone without it. Unkeyed mode uses plain SHA-256 — still
/// tamper-evident against corruption and any alteration that doesn't recompute the chain, but an
/// attacker who can write rows can also re-chain; the honest threat model lives in the spec. The chain is
/// backward-linked, so it cannot by itself detect tail truncation (dropping the newest rows leaves a
/// shorter, internally-consistent chain); <see cref="ComputeHeadAnchor"/> (ADR-0025) closes that gap with a
/// committed head commitment. Pure and deterministic (no time, I/O, or randomness), so it is golden-testable
/// and safe in the core.
/// </summary>
public static class ChainHash
{
    /// <summary>The digest length in bytes (SHA-256 / HMAC-SHA256).</summary>
    public const int Length = 32;

    // Domain-separation tags: each keeps one hash family's preimages apart from every other family's under the
    // same key, so a head anchor or re-chain marker can never collide with a row hash. The trailing NUL keeps a
    // tag unambiguous. Frozen: the known-answer goldens pin the bytes they frame.
    private const string HeadAnchorTag = "metatron:head\0";
    private const string RechainMarkerTag = "metatron:rechain\0";

    /// <summary>The genesis anchor: 32 zero bytes precede the first chained event.</summary>
    public static byte[] Genesis => new byte[Length];

    /// <summary>
    /// Computes the chain hash for <paramref name="frame"/> given its predecessor's
    /// <paramref name="previous"/> chain hash (use <see cref="Genesis"/> for the first chained event).
    /// <paramref name="key"/> selects keyed (HMAC-SHA256) vs unkeyed (SHA-256) mode — verification must
    /// use the same mode and key as writing.
    /// </summary>
    public static byte[] Compute(byte[]? key, byte[] previous, ChainFrame frame)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(frame);
        RequireHashLength(previous, "Previous chain hash");

        return Digest(key, Encode(previous, frame));
    }

    /// <summary>
    /// Computes the tamper-evident <b>head anchor</b> (Metatron ADR-0025): a MAC over a small frozen encoding of
    /// the log's true head — its highest <paramref name="headSequence"/> and that row's
    /// <paramref name="headChainHash"/>. The store commits this anchor in a single-row table on every
    /// append, so dropping the newest rows (tail truncation) is detectable: the surviving log's actual head
    /// no longer matches the recorded anchor. <paramref name="key"/> selects the same keyed (HMAC-SHA256) /
    /// unkeyed (SHA-256) mode as <see cref="Compute"/> — keyed makes the anchor unforgeable by a
    /// non-key-holder; unkeyed still catches a tail deleted without a new anchor. A commit lost whole to power loss takes its
    /// anchor with it, so no anchor sees it. Pure
    /// and deterministic, so it is golden-testable and safe in the core.
    /// </summary>
    public static byte[] ComputeHeadAnchor(byte[]? key, long headSequence, byte[] headChainHash)
    {
        ArgumentNullException.ThrowIfNull(headChainHash);
        RequireHashLength(headChainHash, "Head chain hash");

        return Digest(key, EncodeHeadAnchor(headSequence, headChainHash));
    }

    /// <summary>
    /// Computes the tamper-evident <b>re-chain marker</b> MAC (Metatron ADR-0086). A bounded, multi-transaction re-chain
    /// commits between its transactions a log whose chain has exactly one deliberate break: every row below
    /// <paramref name="breakSequence"/> already carries its new chain hash, while the row AT
    /// <paramref name="breakSequence"/> (and everything after it) still chains from the old hash of its predecessor.
    /// The marker records both sides of the break — <paramref name="oldPredecessorHash"/>, the hash the row at the
    /// break still chains from, and <paramref name="newPredecessorHash"/>, the hash now stored on the row before it —
    /// and this MAC binds them together, so verification can step across that one break and no other. Binding both
    /// hashes stops a splice: a marker cannot glue a prefix and a suffix that were not produced together by the key
    /// holder. <paramref name="key"/> selects the same keyed (HMAC-SHA256) / unkeyed (SHA-256) mode as
    /// <see cref="Compute"/>. Pure and deterministic, so it is golden-testable and safe in the core.
    /// </summary>
    public static byte[] ComputeRechainMarker(byte[]? key, long breakSequence, byte[] oldPredecessorHash, byte[] newPredecessorHash)
    {
        ArgumentNullException.ThrowIfNull(oldPredecessorHash);
        ArgumentNullException.ThrowIfNull(newPredecessorHash);
        RequireHashLength(oldPredecessorHash, "Old predecessor chain hash");
        RequireHashLength(newPredecessorHash, "New predecessor chain hash");

        return Digest(key, EncodeRechainMarker(breakSequence, oldPredecessorHash, newPredecessorHash));
    }

    // Keyed mode is HMAC-SHA256 under the chain key; unkeyed mode is plain SHA-256. Every chain computation picks
    // its mode here, so the row hash, the head anchor and the re-chain marker can never disagree on it.
    private static byte[] Digest(byte[]? key, byte[] input) =>
        key is null ? SHA256.HashData(input) : HMACSHA256.HashData(key, input);

    // Every hash these computations chain from or bind must be one digest long; "what" names it in the message.
    private static void RequireHashLength(byte[] value, string what, [CallerArgumentExpression(nameof(value))] string? parameterName = null)
    {
        if (value.Length != Length)
            throw new ArgumentException($"{what} must be {Length} bytes.", parameterName);
    }

    // Canonical re-chain marker layout (frozen — the known-answer golden pins these exact bytes). Same discipline
    // as the head anchor: a distinct domain-separation tag first (so a marker MAC can never collide with a row
    // hash or a head anchor under the same key), big-endian integers, length-prefixed blobs. Field order:
    //   "metatron:rechain\0" tag   (len + UTF-8)
    //   break_sequence            (8 bytes BE)
    //   old_predecessor_hash      (len + 32 raw bytes)
    //   new_predecessor_hash      (len + 32 raw bytes)
    private static byte[] EncodeRechainMarker(long breakSequence, byte[] oldPredecessorHash, byte[] newPredecessorHash)
    {
        using var buffer = new MemoryStream(128);
        WriteString(buffer, RechainMarkerTag);
        WriteInt64(buffer, breakSequence);
        WriteBytes(buffer, oldPredecessorHash);
        WriteBytes(buffer, newPredecessorHash);
        return buffer.ToArray();
    }

    // Canonical head-anchor layout (frozen — the known-answer golden pins these exact bytes; a drift here
    // would silently weaken tail-truncation detection). Mirrors Encode's discipline: big-endian integer,
    // length-prefixed blob. A domain-separation tag leads the encoding so a head anchor can never collide
    // with a per-row chain hash even under the same key. Field order:
    //   "metatron:head\0" tag (len + UTF-8)
    //   head_sequence       (8 bytes BE)
    //   head_chain_hash     (len + 32 raw bytes)
    private static byte[] EncodeHeadAnchor(long headSequence, byte[] headChainHash)
    {
        using var buffer = new MemoryStream(64);
        WriteString(buffer, HeadAnchorTag);
        WriteInt64(buffer, headSequence);
        WriteBytes(buffer, headChainHash);
        return buffer.ToArray();
    }

    // Canonical byte layout (frozen — a chain that drifts across refactors is worse than none; the
    // known-answer golden test pins these exact bytes). All integers are big-endian. Every variable-
    // length field is preceded by a 4-byte big-endian byte-length prefix, so adjacent fields can never
    // be re-split into a colliding encoding ("ab","c" != "a","bc"). Nullable fields are preceded by a
    // presence byte (0 = null, 1 = present), so null and empty string are distinct. Field order:
    //   previous chain hash (32 raw bytes)
    //   id                  (len + UTF-8)
    //   sequence            (8 bytes BE)
    //   occurred_at text    (len + UTF-8, exactly as stored)
    //   stream_id           (len + UTF-8)
    //   kind                (len + UTF-8)
    //   payload_codec       (8 bytes BE)
    //   stored payload      (len + raw stored bytes — post-codec, see ChainFrame)
    //   schema_version      (4 bytes BE)
    //   correlation_id      (presence byte [+ len + UTF-8])
    //   causation_id        (presence byte [+ len + UTF-8])
    //   metadata            (presence byte [+ len + UTF-8])
    private static byte[] Encode(byte[] previous, ChainFrame frame)
    {
        using var buffer = new MemoryStream(256 + frame.StoredPayload.Length);
        buffer.Write(previous);
        WriteString(buffer, frame.Id);
        WriteInt64(buffer, frame.Sequence);
        WriteString(buffer, frame.OccurredAtText);
        WriteString(buffer, frame.StreamId);
        WriteString(buffer, frame.Kind);
        WriteInt64(buffer, frame.PayloadCodec);
        WriteBytes(buffer, frame.StoredPayload);
        WriteInt32(buffer, frame.SchemaVersion);
        WriteOptionalString(buffer, frame.CorrelationId);
        WriteOptionalString(buffer, frame.CausationId);
        WriteOptionalString(buffer, frame.Metadata);
        return buffer.ToArray();
    }

    private static void WriteString(MemoryStream buffer, string value) =>
        WriteBytes(buffer, Encoding.UTF8.GetBytes(value));

    private static void WriteOptionalString(MemoryStream buffer, string? value)
    {
        if (value is null)
        {
            buffer.WriteByte(0);
            return;
        }

        buffer.WriteByte(1);
        WriteString(buffer, value);
    }

    private static void WriteBytes(MemoryStream buffer, byte[] bytes)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        buffer.Write(length);
        buffer.Write(bytes);
    }

    private static void WriteInt32(MemoryStream buffer, int value)
    {
        Span<byte> span = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(span, value);
        buffer.Write(span);
    }

    private static void WriteInt64(MemoryStream buffer, long value)
    {
        Span<byte> span = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(span, value);
        buffer.Write(span);
    }
}
