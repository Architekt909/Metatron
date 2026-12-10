using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Metatron.Sqlite;

/// <summary>
/// The address of one payload data key (Metatron ADR-0018, ADR-0103): a whole stream (<see cref="Label"/> is
/// <see langword="null"/>), or a labelled subset of one stream. Everything that must tell two scopes apart (the key
/// table row, the in-memory cache, the additional authenticated data and the external key-encryption key name) is derived
/// here, so those four can never disagree. The unlabelled form is byte-for-byte what every prior release wrote (the
/// stream id as TEXT, and its UTF-8 bytes as AAD), so existing logs read unchanged.
/// </summary>
/// <remarks>
/// The labelled forms cannot collide with an unlabelled stream, or with another pair, however the names are chosen.
/// The labelled key row uses a BLOB key: SQLite never treats a BLOB as equal to a TEXT value (its storage classes
/// compare by class first), so the row cannot be the row of any stream. The same bytes are the additional authenticated
/// data, and start with 0xFF, a byte that never appears in UTF-8 and so never starts a stream's own AAD. Inside, the
/// stream length is written first, so "a:b" + "c" and "a" + "b:c" are two different byte strings.
/// </remarks>
internal readonly record struct PayloadKeyScope(string StreamId, string? Label)
{
    // The first two bytes of a labelled scope key: the 0xFF that no UTF-8 string starts with, then the format version
    // of this layout (a future layout gets another version, never a reinterpretation).
    private const byte LabelledMarker = 0xFF;
    private const byte LabelledFormat = 1;

    // Length of the marker, the format byte, and the 4-byte big-endian stream length that precede the stream's bytes.
    private const int LabelledHeaderLength = 6;

    // The IKeyProvider name prefix of a pair's key-encryption key (ADR-0103). Distinct from the stream form
    // (SqliteEventStore.ScopeKekName's "metatron-scope-kek:"), and neither prefix is a prefix of the other.
    private const string LabelledKekPrefix = "metatron-label-kek:";

    /// <summary>A bare stream id is that stream's unlabelled scope.</summary>
    public static implicit operator PayloadKeyScope(string streamId) => new(streamId, Label: null);

    /// <summary>Whether this scope is a labelled subset rather than a whole stream.</summary>
    internal bool IsLabelled => Label is not null;

    /// <summary>The unlabelled scope of the same stream: the key that wraps every label of the stream (ADR-0103).</summary>
    internal PayloadKeyScope StreamScope => new(StreamId, Label: null);

    /// <summary>
    /// The bytes authenticated (not stored) with both the payload and the wrapped key. Unlabelled: the stream's UTF-8 bytes
    /// (ADR-0036, ADR-0069). Labelled: <c>0xFF 0x01 || streamByteLength (4 bytes, big-endian) || stream UTF-8 || label ASCII</c>.
    /// <see cref="Encoding.UTF8"/> writes the bytes of U+FFFD for an unpaired surrogate, so these bytes do not always
    /// decode back to <see cref="StreamId"/>.
    /// </summary>
    internal byte[] Aad => Label is null ? Encoding.UTF8.GetBytes(StreamId) : LabelledBytes(StreamId, Label);

    /// <summary>The value of the scope's key-table row: TEXT for a stream, the labelled bytes as a BLOB for a pair.</summary>
    internal object StoredKey => Label is null ? StreamId : LabelledBytes(StreamId, Label);

    /// <summary>
    /// The external key-encryption key's name in the key provider. A pair's name carries the stream's length, then the
    /// stream, then the label, so no two pairs share a name; a stream with a ':' in its id cannot imitate another pair.
    /// </summary>
    internal string KekName => Label is null
        ? SqliteEventStore.ScopeKekName(StreamId)
        : string.Create(CultureInfo.InvariantCulture, $"{LabelledKekPrefix}{StreamId.Length}:{StreamId}:{Label}");

    /// <summary>A human name for messages: unlabelled text keeps the wording earlier releases used.</summary>
    internal string Describe() => Label is null
        ? $"Stream scope '{StreamId}'"
        : $"Key scope '{Label}' of stream '{StreamId}'";

    /// <summary>The same name in mid-sentence, again keeping the wording earlier releases used for unlabelled text.</summary>
    internal string DescribeMidSentence() => Label is null
        ? $"scope '{StreamId}'"
        : $"key scope '{Label}' of stream '{StreamId}'";

    /// <summary>The value a refused revocation reports as its scope: the stream id for a stream, the description for a pair.</summary>
    internal string ReportedName => Label is null ? StreamId : Describe();

    // The labelled key bytes: 0xFF 0x01 || the stream's UTF-8 length (4 bytes, big-endian) || stream UTF-8 || label ASCII.
    // The length prefix is what makes the (stream, label) split unambiguous; the label is ASCII by EventData.ValidateKeyScope.
    private static byte[] LabelledBytes(string streamId, string label)
    {
        var streamByteLength = Encoding.UTF8.GetByteCount(streamId);
        var bytes = new byte[LabelledHeaderLength + streamByteLength + Encoding.ASCII.GetByteCount(label)];
        bytes[0] = LabelledMarker;
        bytes[1] = LabelledFormat;
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(2, 4), streamByteLength);
        Encoding.UTF8.GetBytes(streamId, bytes.AsSpan(LabelledHeaderLength));
        Encoding.ASCII.GetBytes(label, bytes.AsSpan(LabelledHeaderLength + streamByteLength));
        return bytes;
    }

    // Reads a stored key-table value back into a scope, for the offline re-key that walks every row. A BLOB that is not the
    // layout above was not written by a store, so the re-key stops rather than guess which key it holds.
    internal static PayloadKeyScope FromStoredKey(object storedKey)
    {
        if (storedKey is string streamId)
            return new PayloadKeyScope(streamId, Label: null);

        if (storedKey is not byte[] bytes
            || bytes.Length < LabelledHeaderLength
            || bytes[0] != LabelledMarker
            || bytes[1] != LabelledFormat)
        {
            throw UnreadableStoredKey();
        }

        var streamByteLength = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(2, 4));
        if (streamByteLength < 1 || streamByteLength >= bytes.Length - LabelledHeaderLength)
            throw UnreadableStoredKey();

        try
        {
            var stream = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bytes.AsSpan(LabelledHeaderLength, streamByteLength));
            var label = Encoding.ASCII.GetString(bytes.AsSpan(LabelledHeaderLength + streamByteLength));
            EventData.ValidateKeyScope(label);
            return new PayloadKeyScope(stream, label);
        }
        catch (Exception ex) when (ex is ArgumentException or DecoderFallbackException)
        {
            throw UnreadableStoredKey(ex);
        }
    }

    private static InvalidDataException UnreadableStoredKey(Exception? cause = null) => new(
        "A key-table row has a scope that is neither a stream id nor a well-formed key-scope label: the table was altered outside the store.",
        cause);
}

/// <summary>
/// The stored shape of a key-scoped payload (Metatron ADR-0103): the label travels inside the stored value so the
/// tamper-evident chain, which hashes the payload as stored, covers it with no change to the chain frame or the table.
/// Layout: <c>label length (1 byte) || label ASCII || AES-GCM blob</c>.
/// </summary>
internal static class LabelledPayloadBlob
{
    // The offset of the label within the stored value: one length byte precedes it.
    private const int LabelOffset = 1;

    /// <summary>Prepends the label frame to a sealed AES-GCM blob.</summary>
    internal static byte[] Frame(string label, byte[] sealedBlob)
    {
        var stored = new byte[LabelOffset + label.Length + sealedBlob.Length];
        stored[0] = (byte)label.Length; // fits a byte: EventData.MaxKeyScopeLength is 128
        Encoding.ASCII.GetBytes(label, stored.AsSpan(LabelOffset));
        sealedBlob.CopyTo(stored.AsSpan(LabelOffset + label.Length));
        return stored;
    }

    /// <summary>Reads the label out of a stored value, and the offset where its AES-GCM blob begins.</summary>
    /// <exception cref="InvalidDataException">The value is not a well-formed label frame.</exception>
    internal static (string Label, int SealedOffset) Parse(object storedPayload, long sequence)
    {
        if (storedPayload is byte[] bytes && bytes.Length > LabelOffset)
        {
            int length = bytes[0];
            var sealedOffset = LabelOffset + length;
            if (length is >= 1 and <= EventData.MaxKeyScopeLength && bytes.Length > sealedOffset)
            {
                var label = Encoding.ASCII.GetString(bytes.AsSpan(LabelOffset, length));
                try
                {
                    EventData.ValidateKeyScope(label);
                    return (label, sealedOffset);
                }
                catch (ArgumentException ex)
                {
                    throw Malformed(sequence, ex);
                }
            }
        }

        throw Malformed(sequence, cause: null);
    }

    private static InvalidDataException Malformed(long sequence, Exception? cause) => new(
        string.Create(CultureInfo.InvariantCulture,
            $"The key-scoped payload at sequence {sequence} has a malformed label: it was altered outside the store."),
        cause);
}
