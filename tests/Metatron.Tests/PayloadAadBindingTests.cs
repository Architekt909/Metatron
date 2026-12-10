using System.Security.Cryptography;
using System.Text;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// AAD scope-binding at BOTH crypto layers. ADR-0036: the PAYLOAD AES-GCM binds the row's
/// <c>stream_id</c> as Additional Authenticated Data, so a ciphertext blob encrypted for one stream fails
/// authentication if presented as another. ADR-0069: the per-stream KEY-WRAP now binds the
/// scope as AAD too (and versions the wrap format), so a wrapped key cannot be transplanted between scope
/// rows either — closing the gap the payload layer alone left at the key layer. These are the attack tests
/// plus the back-compat proofs (legacy no-AAD payload codec 2/3 and legacy empty-AAD wrap marker 1 still read).
/// </summary>
public sealed class PayloadAadBindingTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 16, 0, 0, 0, TimeSpan.Zero);

    private static SqliteDatabaseOptions Options(string dbFile) =>
        new() { DataSource = dbFile, Pooling = false, AllowUnencryptedAtRest = true };

    private static EventData Note(string stream, string payload) =>
        new() { StreamId = stream, Kind = "secret.note", Payload = payload, SchemaVersion = 1 };

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    [Fact]
    public void A_payload_blob_cannot_be_transplanted_into_another_stream_even_with_a_matching_key()
    {
        using var path = new TempDbPath();
        var options = Options(path.DbFile);

        // 1) Two encrypted streams. Each gets its OWN data key (scope = stream id); each payload blob is bound
        //    to its stream via AAD (codec 4) and each wrapped key is bound to its scope via AAD (wrap_codec 2).
        using (var store = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new InMemoryKeyProvider()))
        {
            store.Append(Note("alpha", """{"card":"4111-1111-1111-1111"}"""));  // sequence 1
            store.Append(Note("beta", """{"card":"5555-5555-5555-4444"}"""));   // sequence 2
        }

        var factory = new SqliteConnectionFactory(options);
        SqliteRaw.ReadPayloadCodec(factory, 1).Should().Be(4);
        SqliteRaw.ReadPayloadCodec(factory, 2).Should().Be(4);

        // 2) THE ATTACK — isolate the PAYLOAD AAD as the sole rejecter. Neutralize the per-stream key difference
        //    WITHOUT tripping the key-layer AAD (ADR-0069): unwrap alpha's data key, then RE-WRAP that same key
        //    VALUE under BETA's scope AAD and store it as beta's wrapped key. Now beta's key-unwrap succeeds
        //    (its wrap is correctly bound to "beta") and yields ALPHA's data key — exactly the key alpha's blob
        //    was encrypted under. Then transplant alpha's ciphertext into beta's row.
        var master = new InMemoryKeyProvider().GetOrCreateKey(SqliteEventStore.PayloadMasterKeyName);
        var alphaDataKey = PayloadCrypto.Decrypt(master, SqliteRaw.ReadWrappedKey(factory, "alpha"), Utf8("alpha"));
        SqliteRaw.WriteWrappedKey(factory, "beta", PayloadCrypto.Encrypt(master, alphaDataKey, Utf8("beta")));
        SqliteRaw.WritePayloadBlob(factory, 2, SqliteRaw.ReadPayloadBlob(factory, 1));

        // 3) Reading beta now uses the CORRECT key but the WRONG payload AAD ("beta" ≠ the bound "alpha"), so
        //    the GCM tag fails — the transplant is rejected, never decrypted to valid-but-wrong plaintext.
        using var reopened = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new InMemoryKeyProvider());

        var act = () => reopened.ReadFrom();
        act.Should().Throw<AuthenticationTagMismatchException>();
    }

    [Fact]
    public void A_wrapped_key_cannot_be_transplanted_between_scope_rows()
    {
        // ADR-0069 — the KEY-LAYER analogue of the payload transplant test. A wrapped per-stream key is bound to
        // its scope as AAD (wrap_codec 2), so copying alpha's wrapped key into beta's row (keeping marker 2)
        // makes beta's key-UNWRAP fail: the wrap authenticates "alpha", not "beta". Before ADR-0069 (empty-AAD
        // wrap) this swap unwrapped alpha's data key under beta and was caught only at the payload layer.
        using var path = new TempDbPath();
        var options = Options(path.DbFile);

        using (var store = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new InMemoryKeyProvider()))
        {
            store.Append(Note("alpha", """{"card":"4111-1111-1111-1111"}"""));
            store.Append(Note("beta", """{"card":"5555-5555-5555-4444"}"""));
        }

        var factory = new SqliteConnectionFactory(options);
        SqliteRaw.ReadWrapCodec(factory, "alpha").Should().Be(2); // master-wrap, scope-AAD (non-revocable provider)
        SqliteRaw.ReadWrapCodec(factory, "beta").Should().Be(2);

        // Transplant alpha's scope-bound wrapped key into beta's row (marker stays 2).
        SqliteRaw.WriteWrappedKey(factory, "beta", SqliteRaw.ReadWrappedKey(factory, "alpha"));

        using var reopened = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new InMemoryKeyProvider());

        // Reading beta forces the key-unwrap with StreamAad("beta") over a blob bound to "alpha" → tag mismatch
        // at the KEY layer, before any payload is even decrypted.
        var act = () => reopened.ReadFrom();
        act.Should().Throw<AuthenticationTagMismatchException>();
    }

    [Fact]
    public void New_scope_key_rows_carry_wrap_codec_2_under_a_non_revocable_provider()
    {
        // Fresh writes use the current key-wrap framing (ADR-0069 marker 2 = master-wrap + scope-AAD), the
        // key-layer analogue of fresh payloads carrying codec 4/5. Marker 1 (empty AAD) is legacy-read-only.
        using var path = new TempDbPath();
        var options = Options(path.DbFile);
        using (var store = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new InMemoryKeyProvider()))
        {
            store.Append(Note("s", """{"v":1}"""));
        }

        SqliteRaw.ReadWrapCodec(new SqliteConnectionFactory(options), "s").Should().Be(2);
    }

    [Fact]
    public void The_same_blob_in_its_own_stream_still_round_trips()
    {
        // Positive control: the AAD binds to stream id, so a blob read back IN ITS OWN stream decrypts fine —
        // the binding rejects cross-stream transplant without breaking normal reads.
        using var path = new TempDbPath();
        using var store = new SqliteEventStore(
            new SqliteConnectionFactory(Options(path.DbFile)), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new InMemoryKeyProvider());

        var appended = store.Append(Note("alpha", """{"card":"4111-1111-1111-1111"}"""));
        var read = store.ReadFrom(0);
        read.Should().ContainSingle();
        read[0].Payload.Should().Be(appended.Payload);
    }

    [Fact]
    public void Legacy_no_aad_codec_2_rows_still_decrypt_after_the_change()
    {
        // Back-compat (payload layer): data written BEFORE ADR-0036 carries codec 2/3 and was encrypted with NO
        // AAD. The read path must still decode it. Manufacture a genuine codec-2 row: unwrap the stream's real
        // data key (its wrap is now scope-AAD, marker 2 — ADR-0069), re-encrypt the payload with NO AAD, write
        // it back, and flip the payload marker to 2 — exactly what a pre-ADR-0036 store stored.
        using var path = new TempDbPath();
        var options = Options(path.DbFile);
        const string streamId = "legacy";
        const string payload = """{"legacy":"value"}""";

        using (var store = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new InMemoryKeyProvider()))
        {
            store.Append(Note(streamId, payload)); // sequence 1, payload codec 4 (current)
        }

        var factory = new SqliteConnectionFactory(options);
        var masterKey = new InMemoryKeyProvider().GetOrCreateKey(SqliteEventStore.PayloadMasterKeyName);
        // Unwrap the data key with the SCOPE as AAD (the current wrap framing, marker 2 — ADR-0069).
        var dataKey = PayloadCrypto.Decrypt(masterKey, SqliteRaw.ReadWrappedKey(factory, streamId), Utf8(streamId));
        var legacyBlob = PayloadCrypto.Encrypt(dataKey, Utf8(payload), PayloadCrypto.NoAssociatedData);
        SqliteRaw.WritePayloadBlob(factory, 1, legacyBlob);
        SqliteRaw.SetPayloadCodec(factory, 1, 2); // payload codec 2 = legacy AES-GCM-verbatim, no AAD

        using var reopened = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new InMemoryKeyProvider());
        var read = reopened.ReadFrom(0);
        read.Should().ContainSingle();
        read[0].Payload.Should().Be(payload);
    }

    [Fact]
    public void Legacy_no_aad_codec_3_rows_still_decompress_and_decrypt_after_the_change()
    {
        // Back-compat (payload layer), the compressed framing: codec 3 is codec 2 over the codec's compressed bytes —
        // compress, then encrypt with NO AAD. Manufacture one the same way: unwrap the stream's real data key, encrypt
        // the zstd-compressed payload with no AAD, write it back and flip the marker to 3. A store with the codec
        // configured must decrypt it, then decompress it, back to the exact original.
        using var path = new TempDbPath();
        var options = Options(path.DbFile);
        const string streamId = "legacy-compressed";
        var payload = $$"""{"legacy":"{{new string('z', 400)}}"}""";
        var codec = new ZstdPayloadCodec();

        using (var store = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(), codec, compressionMinBytes: 64,
            payloadKeyProvider: new InMemoryKeyProvider()))
        {
            store.Append(Note(streamId, payload)); // sequence 1, payload codec 5 (current: compressed, then AAD-bound)
        }

        var factory = new SqliteConnectionFactory(options);
        SqliteRaw.ReadPayloadCodec(factory, 1).Should().Be(5, "precondition: the current store compressed, then encrypted the row");
        var masterKey = new InMemoryKeyProvider().GetOrCreateKey(SqliteEventStore.PayloadMasterKeyName);
        var dataKey = PayloadCrypto.Decrypt(masterKey, SqliteRaw.ReadWrappedKey(factory, streamId), Utf8(streamId));
        var legacyBlob = PayloadCrypto.Encrypt(dataKey, codec.Encode(Utf8(payload)), PayloadCrypto.NoAssociatedData);
        SqliteRaw.WritePayloadBlob(factory, 1, legacyBlob);
        SqliteRaw.SetPayloadCodec(factory, 1, 3); // payload codec 3 = legacy AES-GCM over compressed bytes, no AAD

        using var reopened = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(), codec, compressionMinBytes: 64,
            payloadKeyProvider: new InMemoryKeyProvider());
        reopened.ReadFrom(0).Select(e => e.Payload).Should().Equal(payload);
    }

    [Fact]
    public void Legacy_empty_aad_wrap_codec_1_rows_still_unwrap_after_the_change()
    {
        // Back-compat (key layer, ADR-0069): a database written before this change has wrap_codec 1 — the data
        // key wrapped with EMPTY AAD. The read path must still unwrap it via the legacy fallback. Manufacture
        // one: unwrap the current scope-AAD data key, RE-wrap it with NO AAD, store it, and set wrap_codec = 1.
        // A fresh store must still read the row's payload back to the exact original.
        using var path = new TempDbPath();
        var options = Options(path.DbFile);
        const string streamId = "old";
        const string payload = """{"old":"row"}""";

        using (var store = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new InMemoryKeyProvider()))
        {
            store.Append(Note(streamId, payload));
        }

        var factory = new SqliteConnectionFactory(options);
        var masterKey = new InMemoryKeyProvider().GetOrCreateKey(SqliteEventStore.PayloadMasterKeyName);
        var dataKey = PayloadCrypto.Decrypt(masterKey, SqliteRaw.ReadWrappedKey(factory, streamId), Utf8(streamId));
        // Re-wrap the SAME data key with EMPTY AAD = the pre-ADR-0069 wrap framing, and mark the row legacy.
        SqliteRaw.WriteWrappedKey(factory, streamId, PayloadCrypto.Encrypt(masterKey, dataKey, PayloadCrypto.NoAssociatedData));
        SqliteRaw.SetWrapCodec(factory, streamId, 1);

        using var reopened = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new InMemoryKeyProvider());
        var read = reopened.ReadFrom(0);
        read.Should().ContainSingle();
        read[0].Payload.Should().Be(payload); // unwrapped via the legacy marker-1 (empty-AAD) path
    }

    [Fact]
    public void PayloadCrypto_rejects_a_blob_under_a_different_aad_with_the_same_key()
    {
        // Unit-level proof of the binding itself, independent of the store: same key, different AAD ⇒ the GCM
        // tag fails. This is exactly what makes both the cross-stream payload transplant and the cross-scope
        // wrapped-key transplant above fail.
        var key = RandomNumberGenerator.GetBytes(PayloadCrypto.KeyLength);
        var plaintext = Utf8("""{"secret":true}""");

        var blobForAlpha = PayloadCrypto.Encrypt(key, plaintext, Utf8("alpha"));

        PayloadCrypto.Decrypt(key, blobForAlpha, Utf8("alpha")).Should().Equal(plaintext);

        var underBeta = () => PayloadCrypto.Decrypt(key, blobForAlpha, Utf8("beta"));
        underBeta.Should().Throw<AuthenticationTagMismatchException>();

        // The no-AAD framing (legacy codec 2/3 and legacy wrap marker 1 read paths) also fails on an AAD-bound
        // blob — the framings are not silently interchangeable, which is why each carries a distinct marker.
        var underNoAad = () => PayloadCrypto.Decrypt(key, blobForAlpha, PayloadCrypto.NoAssociatedData);
        underNoAad.Should().Throw<AuthenticationTagMismatchException>();
    }
}
