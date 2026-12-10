using System.Security.Cryptography;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Adversarial coverage of the payload-encryption substrate (ADR-0018). Round-trip and
/// ciphertext-at-rest live in ShreddingOracleTests; this adds the FUZZ dimension: corrupting any byte of a
/// stored AES-GCM blob fails loud, tampering with the codec marker is detected by the chain, and the nonce is
/// unique per append (a repeated nonce under one key is catastrophic for AES-GCM). Uses the shared
/// corruption harness (<see cref="Corrupt"/>, <see cref="SqliteRaw"/>).
/// </summary>
public sealed class PayloadEncryptionFuzzTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int i) => new()
    {
        StreamId = "s",
        Kind = "k.v1",
        Payload = $$"""{"i":{{i}}}""",
        SchemaVersion = 1,
    };

    private static SqliteEventStore EncryptedStore(SqliteDatabaseOptions options) =>
        new(new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new InMemoryKeyProvider());

    [Fact]
    [Trait("Category", "Release")] // 26 s on the Mac, suite of 2026-11-09
    public void Corrupting_any_byte_of_an_encrypted_payload_fails_loud_on_read()
    {
        // For EVERY byte position in the stored AES-GCM blob (nonce | ciphertext | tag), inverting that byte must fail
        // authentication — a CryptographicException, never wrong-but-plausible plaintext. One store, the blob restored
        // between positions, so the sweep is exhaustive rather than sampled.
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true };
        using var store = EncryptedStore(options);
        store.Append(Data(1));

        var factory = new SqliteConnectionFactory(options);
        var blob = SqliteRaw.ReadPayloadBlob(factory, 1);
        for (var position = 0; position < blob.Length; position++)
        {
            SqliteRaw.WritePayloadBlob(factory, 1, Corrupt.FlipByteAt(blob, position));
            var read = () => store.ReadFrom();
            read.Should().Throw<CryptographicException>($"an inverted byte at position {position} of {blob.Length} must fail authentication");

            SqliteRaw.WritePayloadBlob(factory, 1, blob);
            store.ReadFrom().Single().Payload.Should().Be(Data(1).Payload, $"restoring position {position} reads clean again");
        }
    }

    [Fact]
    public void Tampering_with_the_payload_codec_marker_is_caught_by_the_chain()
    {
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true };
        using var store = EncryptedStore(options);
        store.Append(Data(1));
        store.VerifyIntegrity().IsValid.Should().BeTrue();

        // The codec marker is part of the canonical chain encoding (ADR-0017 ChainFrame.PayloadCodec): lying
        // about it (claim the AES-GCM blob is verbatim TEXT) is tamper-evident, not a silent re-interpretation.
        SqliteRaw.Exec(new SqliteConnectionFactory(options), "UPDATE events SET payload_codec = 0 WHERE sequence = 1;");

        var report = store.VerifyIntegrity();
        report.IsValid.Should().BeFalse();
        report.FirstDivergenceSequence.Should().Be(1);
    }

    [Fact]
    [Trait("Category", "Release")] // 37 s on the Mac, suite of 2026-11-09
    public void Each_encrypted_append_uses_a_unique_nonce_under_the_same_key()
    {
        const int n = 500;
        const int aesGcmNonceLength = 12; // the stored blob is nonce | ciphertext | tag, so the nonce is its first 12 bytes

        // synchronous = NORMAL: nonce generation does not depend on when SQLite fsyncs, so the 500 single appends skip a
        // flush each and still exercise the per-append encryption path.
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            Synchronous = SqliteSynchronous.Normal,
        };
        using (var store = EncryptedStore(options))
        {
            for (var i = 1; i <= n; i++)
                store.Append(Data(i)); // all to stream "s" → ONE data key → the nonce must differ every time
        }

        // Every stored blob in one read.
        var nonces = new List<string>(n);
        using (var connection = new SqliteConnectionFactory(options).Open())
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT payload FROM events ORDER BY sequence;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                nonces.Add(Convert.ToHexString(reader.GetFieldValue<byte[]>(0), 0, aesGcmNonceLength));
        }

        nonces.Should().HaveCount(n, "every append stored an encrypted blob");
        nonces.Should().OnlyHaveUniqueItems("a repeated AES-GCM nonce under one key is catastrophic — every append must be unique");
    }
}
