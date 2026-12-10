using System.Collections.Concurrent;
using System.Security.Cryptography;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Payload encryption's failure and erasure edges (Metatron ADR-0018 / ADR-0044 / ADR-0061 / ADR-0069 / ADR-0074): every
/// out-of-band alteration of the key table or an encrypted blob fails loud with a message naming the scope and the
/// cause (never a shredded-looking payload, garbage plaintext, or a raw vendor error), a local shred never reaches out
/// to revoke a key that was never escrowed, every refused erasure says exactly why and what to use instead, and an
/// idempotent retry (ADR-0066) returns its encrypted duplicate when that duplicate's data key is not cached.
/// </summary>
public sealed class SqlitePayloadKeyEdgeTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Note(string stream, string payload = """{"secret":true}""") =>
        new() { StreamId = stream, Kind = "secret.note", Payload = payload, SchemaVersion = 1 };

    private static SqliteConnectionFactory Factory(string dbFile) =>
        new(new SqliteDatabaseOptions { DataSource = dbFile, Pooling = false, AllowUnencryptedAtRest = true });

    private static SqliteEventStore Open(SqliteConnectionFactory factory, IKeyProvider? payloadKeys, IPayloadCodec? codec = null) =>
        new(factory, new ManualClock(Origin), new MonotonicIdGenerator(), codec, compressionMinBytes: 64, payloadKeyProvider: payloadKeys);

    [Fact]
    public void An_encrypted_blob_truncated_below_nonce_plus_tag_fails_loud_saying_so()
    {
        using var path = new TempDbPath();
        var factory = Factory(path.DbFile);
        using var store = Open(factory, new InMemoryKeyProvider());
        store.Append(Note("s"));
        SqliteRaw.Exec(factory, "UPDATE events SET payload = x'0102030405' WHERE sequence = 1;");

        var act = () => store.ReadFrom(0);

        act.Should().Throw<CryptographicException>()
            .WithMessage("Encrypted payload blob is too short to carry nonce + tag; refusing to decode.");
    }

    [Fact]
    public void Reading_an_encrypted_over_compressed_event_without_a_codec_fails_loud_naming_the_missing_codec()
    {
        using var path = new TempDbPath();
        var factory = Factory(path.DbFile);
        var keys = new InMemoryKeyProvider();
        using (var writer = Open(factory, keys, new ZstdPayloadCodec()))
            writer.Append(Note("s", $$"""{"text":"{{new string('a', 400)}}"}"""));

        using var reader = Open(factory, keys, codec: null);
        var act = () => reader.ReadFrom(0);

        act.Should().Throw<InvalidOperationException>().WithMessage(
            "Event at sequence 1 is encrypted-over-compressed (codec *), but no IPayloadCodec is configured to decompress it.");
    }

    [Fact]
    public void A_key_mint_that_cannot_read_its_row_back_fails_loud_instead_of_encrypting_without_a_key()
    {
        // An out-of-band trigger silently drops key-row inserts: the mint's INSERT reports zero rows exactly like a lost
        // first-mint race, but no winner's row exists to converge on. That is key-table tampering, reported as such.
        using var path = new TempDbPath();
        var factory = Factory(path.DbFile);
        using var store = Open(factory, new InMemoryKeyProvider());
        store.Append(Note("warm")); // the schema (and the stream_keys table) exists from here on
        SqliteRaw.Exec(factory, "CREATE TRIGGER drop_key_rows BEFORE INSERT ON stream_keys BEGIN SELECT RAISE(IGNORE); END;");

        var act = () => store.Append(Note("fresh"));

        act.Should().Throw<InvalidOperationException>().WithMessage(
            "Stream scope 'fresh' key mint hit a UNIQUE conflict, but no key row was readable back: the key table was altered out-of-band.");
        store.ReadStream("fresh").Should().BeEmpty();
    }

    [Fact]
    public void An_encrypted_stream_whose_key_row_was_deleted_fails_loud_rather_than_reading_as_shredded()
    {
        // A shred leaves a NULL tombstone row; a MISSING row means the key table was edited. The first reads as the
        // shredded marker, the second must never be mistaken for it.
        using var path = new TempDbPath();
        var factory = Factory(path.DbFile);
        var keys = new InMemoryKeyProvider();
        using (var writer = Open(factory, keys))
            writer.Append(Note("s"));
        SqliteRaw.Exec(factory, "DELETE FROM stream_keys WHERE scope = 's';");

        using var reader = Open(factory, keys);
        var act = () => reader.ReadFrom(0);

        act.Should().Throw<InvalidOperationException>().WithMessage(
            "Stream scope 's' has encrypted payloads but no key row: the key table was altered out-of-band.");
    }

    [Fact]
    public void An_unknown_wrapped_key_format_marker_fails_loud_naming_the_marker()
    {
        using var path = new TempDbPath();
        var factory = Factory(path.DbFile);
        var keys = new InMemoryKeyProvider();
        using (var writer = Open(factory, keys))
            writer.Append(Note("s"));
        SqliteRaw.SetWrapCodec(factory, "s", 9);

        using var reader = Open(factory, keys);
        var act = () => reader.ReadFrom(0);

        act.Should().Throw<InvalidOperationException>().WithMessage(
            "Stream scope 's' has an unknown wrapped-key format marker (wrap_codec 9); refusing to unwrap. The key table was " +
            "written by a newer Metatron or altered out-of-band.");
    }

    [Fact]
    public void A_scopes_external_key_encryption_key_is_fetched_once_per_open_store_not_once_per_read()
    {
        // Under a revocable provider every scope key is double-wrapped under an external KEK (a KMS/vault call). The
        // unwrapped scope key is cached, so repeated reads cost one KEK fetch, not one per read.
        using var path = new TempDbPath();
        var factory = Factory(path.DbFile);
        var kms = new CountingRevocableKeyProvider();
        using (var writer = Open(factory, kms))
            writer.Append(Note("s"));

        using var reader = Open(factory, kms);
        kms.ResetCounts();
        for (var i = 0; i < 3; i++)
            reader.ReadFrom(0).Should().ContainSingle().Which.Payload.Should().Be("""{"secret":true}""");

        kms.FetchesOf("metatron-scope-kek:s").Should().Be(1);
    }

    [Fact]
    public void ShredStreamKey_without_payload_encryption_is_refused_and_says_what_is_missing()
    {
        using var path = new TempDbPath();
        using var store = Open(Factory(path.DbFile), payloadKeys: null);

        var act = () => store.Maintenance.ShredStreamKey("s");

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("ShredStreamKey requires payload encryption (a payloadKeyProvider) to be configured (ADR-0018).");
    }

    [Fact]
    public void RevokeScopeKey_without_payload_encryption_is_refused_and_says_what_is_missing()
    {
        using var path = new TempDbPath();
        using var store = Open(Factory(path.DbFile), payloadKeys: null);

        var act = () => store.Maintenance.RevokeScopeKey("s");

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("RevokeScopeKey requires payload encryption (a payloadKeyProvider) to be configured (ADR-0018/ADR-0061).");
    }

    [Fact]
    public void A_local_shred_of_a_scope_that_was_never_escrowed_does_not_call_out_to_revoke()
    {
        // The scope never held a key, so no external KEK exists for it: the shred seals it locally and must not ask the
        // KMS to destroy a key it never issued.
        using var path = new TempDbPath();
        var kms = new CountingRevocableKeyProvider();
        using var store = Open(Factory(path.DbFile), kms);

        store.Maintenance.ShredStreamKey("never-written");

        kms.Revoked.Should().BeEmpty();
    }

    [Fact]
    public void RevokeScopeKey_under_a_non_revocable_provider_explains_why_and_what_to_use_instead()
    {
        using var path = new TempDbPath();
        using var store = Open(Factory(path.DbFile), new InMemoryKeyProvider());
        store.Append(Note("s"));

        var act = () => store.Maintenance.RevokeScopeKey("s");

        act.Should().Throw<RevocationNotSupportedException>().Which.Message.Should().Be(
            "RevokeScopeKey cannot propagate erasure for scope 's': the configured payload key provider is not revocable " +
            "(not an IRevocableKeyProvider with CanRevoke == true). Wire a revocable provider, such as a DelegateKeyProvider " +
            "with a destroy delegate over a KMS/vault or an OS-keystore provider (ADR-0061), or use ShredStreamKey for a " +
            "local self-contained shred. Failing closed: never a silent local-only downgrade.");
    }

    [Fact]
    public void RevokeScopeKey_of_a_scope_with_no_escrowed_key_explains_why_and_what_to_use_instead()
    {
        using var path = new TempDbPath();
        using var store = Open(Factory(path.DbFile), new CountingRevocableKeyProvider());

        var act = () => store.Maintenance.RevokeScopeKey("never-written");

        act.Should().Throw<RevocationNotSupportedException>().Which.Message.Should().Be(
            "RevokeScopeKey cannot propagate erasure for scope 'never-written': it has no escrowed external key-encryption " +
            "key (it predates revocable configuration, or was minted under a non-revocable provider, so no external key " +
            "exists to revoke). Use ShredStreamKey for a local self-contained shred. Failing closed: nothing was shredded, " +
            "and never a silent local-only downgrade.");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("consent")]
    public void An_idempotent_retry_on_a_reopened_encrypted_store_returns_the_stored_event(string? keyScope)
    {
        // The retry after a crash: the first append committed, the process died, and a fresh store (an empty key cache)
        // retries with the same idempotency key. The duplicate is read and decoded inside the retry's write transaction,
        // so the key-table read must join that transaction. A labelled duplicate (ADR-0103) reads its pair's key and
        // then its stream's. The retry carries different JSON, so a payload taken from the retry instead of the stored row
        // fails the assertion.
        using var path = new TempDbPath();
        var factory = Factory(path.DbFile);
        var keys = new InMemoryKeyProvider();
        var keyed = Note("s") with { IdempotencyKey = "order-7", KeyScope = keyScope };
        EventEnvelope original;
        using (var first = Open(factory, keys))
            original = first.Append(keyed);

        using var reopened = Open(factory, keys);
        var retried = reopened.Append(keyed with { Payload = """{"secret":false}""" });

        retried.Should().BeEquivalentTo(original, "a retry returns the stored event, as it does on an unencrypted store");
        retried.Payload.Should().Be("""{"secret":true}""");
        reopened.ReadFrom(0).Should().ContainSingle("the retry writes no second row");
    }

    [Fact]
    public void An_idempotent_retry_whose_key_the_bounded_cache_evicted_returns_the_stored_event()
    {
        // A cache of one key: the second stream's append evicts the first stream's key, so the retry reads it back from
        // the key table inside its own write transaction, as a reopened store does. The retry carries different JSON, so
        // only the stored row's payload passes the assertion.
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            DataKeyCacheCapacity = 1,
        });
        using var store = Open(factory, new InMemoryKeyProvider());
        var keyed = Note("a") with { IdempotencyKey = "order-7" };
        var original = store.Append(keyed);
        store.Append(Note("b"));

        var retried = store.Append(keyed with { Payload = """{"secret":false}""" });

        retried.Should().BeEquivalentTo(original);
        retried.Payload.Should().Be("""{"secret":true}""");
        store.ReadStream("a").Should().ContainSingle("the retry writes no second row");
    }

    // A revocable in-memory KMS double: deterministic keys per name (so a reopened store unwraps what an earlier
    // instance wrapped), a fetch count per name, and a record of every revocation it was asked for.
    private sealed class CountingRevocableKeyProvider : IRevocableKeyProvider
    {
        private readonly ConcurrentDictionary<string, int> _fetches = new(StringComparer.Ordinal);

        public ConcurrentQueue<string> Revoked { get; } = new();

        public bool CanRevoke => true;

        public byte[] GetOrCreateKey(string name, int sizeInBytes = 32)
        {
            _fetches.AddOrUpdate(name, 1, (_, count) => count + 1);
            return RecordingKeyProvider.DeterministicKey(name, sizeInBytes);
        }

        public void RevokeKey(string name) => Revoked.Enqueue(name);

        public int FetchesOf(string name) => _fetches.TryGetValue(name, out var count) ? count : 0;

        public void ResetCounts() => _fetches.Clear();
    }
}
