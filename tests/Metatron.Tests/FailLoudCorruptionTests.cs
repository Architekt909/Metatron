using System.Security.Cryptography;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Microsoft.Data.Sqlite;

namespace Metatron.Tests;

/// <summary>
/// Negative/fuzz: corruption must fail LOUD, never as wrong-but-plausible data (ADR-0017/0018).
/// These also exercise the shared corruption harness (<see cref="Corrupt"/>, <see cref="SqliteRaw"/>,
/// <see cref="FileCorrupt"/>) the other negative tests build on. The umbrella rule every case asserts: the
/// outcome is a typed exception, not silent garbage.
/// </summary>
public sealed class FailLoudCorruptionTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int i) => new()
    {
        StreamId = "s",
        Kind = "k.v1",
        Payload = $$"""{"i":{{i}}}""",
        SchemaVersion = 1,
    };

    [Fact]
    public void A_smashed_database_header_fails_loud_on_reopen()
    {
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true };

        using (var store = new SqliteEventStore(new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator()))
        {
            store.Append(Data(1));
            store.Append(Data(2));
        } // disposed → file released (pooling off)

        FileCorrupt.SmashHeader(path.DbFile);

        // Reopening reads the header and must reject the non-database LOUDLY — and actionably, not as a raw
        // vendor "file is not a database" leak. SQLITE_NOTADB covers both a smashed header and a
        // wrong/missing key, so the library translates it the same way at the open boundary.
        var act = () =>
        {
            using var reopened = new SqliteEventStore(new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator());
            _ = reopened.ReadFrom();
        };
        var thrown = act.Should().Throw<InvalidOperationException>();
        thrown.WithMessage("*Could not open the Metatron database*");
        thrown.WithInnerException<SqliteException>();
        thrown.Which.Message.Should().NotContain("file is not a database");
    }

    [Fact]
    public void A_corrupted_encrypted_payload_fails_loud_on_read_never_as_garbage()
    {
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true };

        using (var store = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new InMemoryKeyProvider()))
        {
            store.Append(Data(1));
        }

        // Flip a byte of the stored AES-GCM blob (the last byte is in the tag) — auth must fail on decrypt.
        var factory = new SqliteConnectionFactory(options);
        var blob = SqliteRaw.ReadPayloadBlob(factory, 1);
        SqliteRaw.WritePayloadBlob(factory, 1, Corrupt.FlipLastByte(blob));

        using var reopened = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new InMemoryKeyProvider());
        var act = () => reopened.ReadFrom();
        act.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void A_truncated_encrypted_payload_blob_fails_loud()
    {
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true };

        using (var store = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new InMemoryKeyProvider()))
        {
            store.Append(Data(1));
        }

        // Chop the blob to one byte below the nonce + tag floor, so the length guard itself is pinned (a guard that
        // checked only the nonce would let this through to a slicing error) — decode must refuse, not return garbage.
        const int aesGcmNonceLength = 12;
        const int aesGcmTagLength = 16;
        var factory = new SqliteConnectionFactory(options);
        var blob = SqliteRaw.ReadPayloadBlob(factory, 1);
        SqliteRaw.WritePayloadBlob(factory, 1, Corrupt.TruncateTo(blob, aesGcmNonceLength + aesGcmTagLength - 1));

        using var reopened = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new InMemoryKeyProvider());
        var act = () => reopened.ReadFrom();
        act.Should().Throw<CryptographicException>().WithMessage("*too short to carry nonce + tag*");
    }
}
