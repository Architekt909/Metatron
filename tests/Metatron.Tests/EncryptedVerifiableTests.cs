using Metatron;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// KILLER FEATURE, proven by execution: a content-ENCRYPTED log whose tamper-evident chain is VERIFIABLE
/// WITHOUT the content key. Payloads are AES-GCM encrypted under a private payload key (ADR-0018); the file
/// is NOT whole-file page-encrypted (so anyone can open it); and the chain (ADR-0017) is computed over the
/// STORED ciphertext — <see cref="SqliteEventStore.VerifyIntegrity(long, long)"/> frames the payload as-stored and never
/// decodes it. So a verifier holding only the (publishable) chain key can prove integrity and catch any
/// tampering while being cryptographically unable to read a single payload. This is the basis of a
/// publicly-auditable-yet-confidential log: hand out the verify key, never the read key.
/// </summary>
public sealed class EncryptedVerifiableTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 15, 0, 0, 0, TimeSpan.Zero);

    // NO Password ⇒ no whole-file page encryption ⇒ the file is openable by anyone. Confidentiality comes from
    // per-payload AES-GCM (the private payload key), not from locking the whole file — which is exactly what
    // makes "verify without read" possible.
    private static SqliteConnectionFactory OpenableFactory(string dbFile) =>
        new(new SqliteDatabaseOptions { DataSource = dbFile, Pooling = false, AllowUnencryptedAtRest = true });

    private static SqliteEventStore Store(string dbFile, IKeyProvider chainKey, IKeyProvider? contentKey) =>
        new(OpenableFactory(dbFile), new ManualClock(Origin), new MonotonicIdGenerator(),
            chainKeyProvider: chainKey, payloadKeyProvider: contentKey);

    private static EventData Note(string streamId, string payload) =>
        new() { StreamId = streamId, Kind = "secret.note", Payload = payload, SchemaVersion = 1 };

    [Fact]
    public void A_payload_encrypted_log_verifies_and_catches_tampering_without_the_content_key()
    {
        using var path = new TempDbPath();
        var chainKey = new InMemoryKeyProvider();   // PUBLISHABLE — the verify key
        var contentKey = new InMemoryKeyProvider(); // PRIVATE — the read key (a separate provider/key)

        // 1) The owner writes sensitive payloads, payload-encrypted, on an openable (non-page-encrypted) file.
        using (var writer = Store(path.DbFile, chainKey, contentKey))
        {
            writer.Append(Note("subject-1", "{\"ssn\":\"123-45-6789\"}"));
            writer.Append(Note("subject-1", "{\"path\":\"C:/Users/secret/notes.txt\"}"));
            writer.Append(Note("subject-2", "{\"email\":\"private@example.com\"}"));
        }

        // 2) A VERIFIER holding ONLY the publishable chain key (no content key) proves integrity...
        using (var verifier = Store(path.DbFile, chainKey, contentKey: null))
        {
            verifier.VerifyIntegrity().IsValid
                .Should().BeTrue("the chain verifies over the STORED ciphertext, which needs no content key");

            // ...and is cryptographically unable to read the content — decoding an encrypted payload without
            // the key fails loud (never returns plaintext or garbage).
            var read = () => verifier.ReadFrom(0).ToList();
            read.Should().Throw<InvalidOperationException>()
                .WithMessage("*payload-encrypted*")
                .WithMessage("*no payloadKeyProvider*");
        }

        // 3) Someone edits a row out-of-band (a different tool quietly rewriting stored bytes). The key-less verifier STILL
        //    catches it — tamper-evidence does not depend on read access.
        SqliteRaw.Exec(OpenableFactory(path.DbFile), "UPDATE events SET payload = X'00010203' WHERE sequence = 2;");
        using (var verifier = Store(path.DbFile, chainKey, contentKey: null))
        {
            var report = verifier.VerifyIntegrity();
            report.IsValid.Should().BeFalse("an out-of-band edit of the ciphertext is caught without the content key");
            report.FirstDivergenceSequence.Should().Be(2);
        }
    }
}
