using System.Text;
using Metatron.Security;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

// How a payload is stored: the published payload_codec markers (PayloadCodecMarker), compression (ADR-0007) and per-stream encryption
// (ADR-0018, ADR-0036), and the exact inverse on read.
public sealed partial class SqliteEventStore
{
    // Inverse of the storage pipeline: codec 0 is plain TEXT; the configured codec's id is a compressed
    // BLOB; codecs 2/3/4/5 and 256/257 are AES-GCM blobs (ADR-0018/ADR-0036/ADR-0103) — decrypted under the scope's data
    // key, with a shredded scope reading back as the defined marker (never garbage), then decompressed when the
    // inner bytes were compressed. 4/5 bind the stream_id as AAD; 2/3 are the legacy no-AAD form and
    // still decrypt unchanged; 256/257 carry their label in the stored value and bind the (stream, label) pair as AAD.
    // Every unknown/unconfigured combination is a loud error. The key-table read runs on the connection, and in the
    // transaction (null in autocommit), that read the row.
    private string DecodePayload(RawEventRow row, SqliteConnection connection, SqliteTransaction? transaction)
    {
        if (row.Codec == PayloadCodecMarker.Verbatim)
            return (string)row.Payload;

        if (PayloadCodecMarker.Classify(row.Codec) == StoredPayloadKind.Encrypted)
        {
            if (_payloadMasterKey is null)
                throw new InvalidOperationException(
                    $"Event at sequence {row.Sequence} is payload-encrypted (codec {row.Codec}), but this store has no payloadKeyProvider configured.");

            var labelled = row.Codec is PayloadCodecMarker.EncryptedVerbatimLabelled or PayloadCodecMarker.EncryptedCompressedLabelled;

            // A labelled row carries its label ahead of the sealed blob, so the key address comes from the stored value.
            var (scope, sealedOffset) = labelled
                ? LabelledRowScope(row.StreamId, row.Payload, row.Sequence)
                : (new PayloadKeyScope(row.StreamId, Label: null), 0);

            var key = GetDataKeyForRead(scope, connection, transaction);
            if (key is null)
                return ShreddedPayload.Json; // the defined shredded result (ADR-0018) — envelope stays readable

            // Codecs 4/5 authenticate the stream_id as AAD (ADR-0036); 256/257 authenticate the whole (stream, label)
            // pair (ADR-0103); 2/3 predate AAD and bind nothing. A blob transplanted to a row in another stream or under
            // another label then fails the GCM tag with the precise, typed AuthenticationTagMismatchException (a
            // CryptographicException) — never valid-but-wrong plaintext. We deliberately let that authenticated-decryption
            // exception propagate as-is: it IS the clear typed signal (same contract as any tampered/corrupted encrypted
            // payload — FailLoudCorruptionTests).
            var aadBound = labelled || row.Codec is PayloadCodecMarker.EncryptedVerbatimAad or PayloadCodecMarker.EncryptedCompressedAad;
            var aad = aadBound ? scope.Aad : PayloadCrypto.NoAssociatedData;
            var plaintext = PayloadCrypto.Decrypt(key, ((byte[])row.Payload).AsSpan(sealedOffset), aad);

            var compressedInner = row.Codec is PayloadCodecMarker.EncryptedCompressed or PayloadCodecMarker.EncryptedCompressedAad
                or PayloadCodecMarker.EncryptedCompressedLabelled;
            if (compressedInner)
            {
                if (_codec is null)
                    throw new InvalidOperationException(
                        $"Event at sequence {row.Sequence} is encrypted-over-compressed (codec {row.Codec}), but no IPayloadCodec is configured to decompress it.");
                plaintext = _codec.Decode(plaintext);
            }

            return Encoding.UTF8.GetString(plaintext);
        }

        if (_codec is null || _codec.CodecId != row.Codec)
            throw new InvalidOperationException(
                $"Event at sequence {row.Sequence} uses payload codec {row.Codec}, but no matching IPayloadCodec is configured.");

        return Encoding.UTF8.GetString(_codec.Decode((byte[])row.Payload));
    }

    // Encodes a payload for storage. With a codec configured and the payload large enough to be worth it, the
    // value is the codec's compressed BLOB (a byte[] binds as a SQLite BLOB) and the marker is the codec id;
    // otherwise the value is the original TEXT and the marker is 0 ("stored verbatim"). Compression runs on the
    // value before SQLite's page-level encryption — compressing ciphertext would not shrink it. Invisible to
    // callers: DecodePayload restores the exact original string on read. Shared with SqliteMaintenance so an
    // in-place payload rewrite re-encodes exactly like a fresh append.
    internal (object Value, long Codec) EncodePayload(string payload)
    {
        if (_codec is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(payload);
            if (bytes.Length >= _compressionMinBytes)
                return (_codec.Encode(bytes), _codec.CodecId);
        }

        return (payload, PayloadCodecMarker.Verbatim);
    }

    // Encrypts an encoded payload under its scope's data key when payload encryption is on (ADR-0018);
    // pass-through otherwise. A labelled scope never reaches the pass-through: RequirePayloadEncryptionForKeyScope refuses
    // that event at the append boundary. Must run under the write gate. Appending to a shredded scope fails closed:
    // a forgotten stream, or a destroyed key scope, must not quietly accumulate new secrets.
    private (object Value, long Codec) EncryptIfConfigured(object value, long codec, PayloadKeyScope scope, SqliteTransaction transaction)
    {
        if (_payloadMasterKey is null)
            return (value, codec);

        var key = GetOrCreateDataKey(scope, transaction)
            ?? throw new InvalidOperationException(
                scope.IsLabelled
                    ? $"{scope.Describe()} was crypto-shredded, or its stream was; appending under it is refused (use a different key scope or stream)."
                    : $"{scope.Describe()} was crypto-shredded; appending to a forgotten stream is refused (use a new stream).");

        return EncryptUnderScope(key, value, codec, scope);
    }

    // Encrypts an encoded payload (TEXT or the codec's compressed BLOB) under its scope's data key, bound to the
    // stream by the AAD (ADR-0036) so it can't be transplanted to another stream and decrypt. Marker 4 = the inner
    // bytes are the verbatim UTF-8 payload; 5 = the configured codec's compressed bytes. Either way the stored value
    // is the AES-GCM blob the chain hashes (ADR-0017). Shared by a fresh append and a payload rewrite, so a rewritten
    // payload is stored exactly as an appended one would be.
    private static (object Value, long Codec) EncryptUnderScope(byte[] key, object value, long codec, PayloadKeyScope scope)
    {
        var plaintext = value as byte[] ?? Encoding.UTF8.GetBytes((string)value);
        var sealedBlob = PayloadCrypto.Encrypt(key, plaintext, scope.Aad);
        if (scope.Label is null)
            return (sealedBlob,
                codec == PayloadCodecMarker.Verbatim ? PayloadCodecMarker.EncryptedVerbatimAad : PayloadCodecMarker.EncryptedCompressedAad);

        // A labelled row (ADR-0103): the stored value carries its label, so a later read or rewrite recovers the pair
        // from the row itself, and the chain (which hashes the stored value) covers the label too.
        return (LabelledPayloadBlob.Frame(scope.Label, sealedBlob),
            codec == PayloadCodecMarker.Verbatim ? PayloadCodecMarker.EncryptedVerbatimLabelled : PayloadCodecMarker.EncryptedCompressedLabelled);
    }

    // The key scope a stored row was encrypted under: the row's label for a labelled codec (ADR-0103), the row's whole
    // stream otherwise. Used by the rewrite paths, which must re-encrypt under the same scope.
    internal static PayloadKeyScope RowKeyScope(string streamId, object storedPayload, long codec, long sequence) =>
        codec is PayloadCodecMarker.EncryptedVerbatimLabelled or PayloadCodecMarker.EncryptedCompressedLabelled
            ? new PayloadKeyScope(streamId, LabelledPayloadBlob.Parse(storedPayload, sequence).Label)
            : new PayloadKeyScope(streamId, Label: null);

    // A labelled row's key scope and the offset of its sealed blob inside the stored value.
    private static (PayloadKeyScope Scope, int SealedOffset) LabelledRowScope(string streamId, object storedPayload, long sequence)
    {
        var (label, sealedOffset) = LabelledPayloadBlob.Parse(storedPayload, sequence);
        return (new PayloadKeyScope(streamId, label), sealedOffset);
    }

    // The Additional Authenticated Data that binds a payload ciphertext to its key scope is PayloadKeyScope.Aad: the UTF-8
    // bytes of the stream id (ADR-0036), or the length-prefixed (stream, label) pair (ADR-0103). The AAD is authenticated
    // into the GCM tag but never stored, so a blob encrypted for one scope fails to decrypt if presented under another.
    // The AAD binds the scope, not the sequence: payload encryption runs before the row's sequence is assigned. A swap of
    // two payloads within one scope is therefore invisible to decryption; the ADR-0017 chain detects it, through
    // VerifyIntegrity.

    // The full storage pipeline for a payload rewrite (compress, then encrypt — ADR-0007/ADR-0018),
    // running on the writer connection inside the maintenance transaction. A shredded scope encodes
    // without encryption: the scope is forgotten, and rewriting its ciphertext to a plaintext redaction
    // marker is exactly the RewritePayload hard-delete companion the ADR names.
    internal (object Value, long Codec) EncodeForRewrite(
        string newPayload, PayloadKeyScope scope, long storedCodec, SqliteTransaction transaction)
    {
        // With no data key this rewrite would store plaintext over an encrypted row, where the scope's shred could never
        // reach the new content. Refused before the replacement is compressed, so a codec failure cannot hide the reason;
        // the throw rolls back the caller's transaction with the row untouched. A row whose key is already shredded is
        // refused too: only a store with the provider can tell that the plaintext redaction is the sanctioned one.
        if (_payloadMasterKey is null && PayloadCodecMarker.Classify(storedCodec) == StoredPayloadKind.Encrypted)
            throw new InvalidOperationException(
                $"An event under {scope.DescribeMidSentence()} cannot be rewritten: this store has no payload encryption, so the "
                + "new payload would be stored unencrypted, out of reach of that scope's shred. Reopen the store with its "
                + "payloadKeyProvider and rewrite again.");

        var (value, codec) = EncodePayload(newPayload);
        if (_payloadMasterKey is null)
            return (value, codec);

        var key = GetOrCreateDataKey(scope, transaction);
        if (key is null)
            return (value, codec);

        return EncryptUnderScope(key, value, codec, scope);
    }

    // Replaces one row's stored payload and its codec marker, inside the caller's maintenance transaction. Only these
    // two columns change: the event keeps its id, sequence, occurred_at, kind and schema_version. The caller re-chains
    // afterwards, because the chain hashes the payload as stored. Shared by the single and the bounded rewrite.
    internal static void UpdateStoredPayload(
        SqliteConnection connection, SqliteTransaction transaction, long sequence, object value, long codec)
    {
        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE events SET payload = $payload, payload_codec = $codec WHERE sequence = $seq;";
        update.Parameters.AddWithValue("$payload", value);
        update.Parameters.AddWithValue("$codec", codec);
        update.Parameters.AddWithValue("$seq", sequence);
        update.ExecuteNonQuery();
    }
}
