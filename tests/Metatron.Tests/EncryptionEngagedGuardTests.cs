using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// ADR-0035 — the encryption-engaged fail-closed guard. A SQLitePCLRaw bundle that
/// is NOT an encryption-capable SQLite3MultipleCiphers build silently ignores <c>PRAGMA key</c> and writes a PLAINTEXT
/// file, so the "whole DB is encrypted" guarantee would be silently false. After migrations materialize page
/// 1, the store proves encryption engaged by checking the file's on-disk header: a plaintext database starts
/// with the cleartext SQLite magic, an encrypted one does not. These tests drive that guard
/// (<see cref="SqliteConnectionFactory.VerifyEncryptionEngagedOrThrow"/>) directly — the ATTACK case feeds it
/// the exact post-open state a non-mc bundle would leave (a real plaintext file under a password-configured
/// factory) and asserts it fails closed; the GREEN cases prove it does not false-positive.
/// </summary>
public sealed class EncryptionEngagedGuardTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 16, 0, 0, 0, TimeSpan.Zero);

    private static EventData Data(int i) => new()
    {
        StreamId = "s",
        Kind = "k.v1",
        Payload = $$"""{"i":{{i}}}""",
        SchemaVersion = 1,
    };

    [Fact]
    public void A_password_configured_store_over_a_plaintext_file_fails_closed()
    {
        using var path = new TempDbPath();

        // 1) Write a genuine PLAINTEXT Metatron database (no password, explicit opt-in) and dispose it — this is
        //    byte-for-byte what a non-mc bundle leaves behind after silently ignoring PRAGMA key: a real SQLite
        //    file whose header is the cleartext magic.
        var plaintextFactory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
        });
        using (var store = new SqliteEventStore(plaintextFactory, new ManualClock(Origin), new MonotonicIdGenerator()))
            store.Append(Data(1)); // materializes page 1 on disk

        // 2) Now a factory that BELIEVES the file is encrypted (a Password is configured). The engaged-guard reads
        //    the on-disk header, sees the cleartext SQLite magic, and refuses — encryption did not engage.
        var keyedFactory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Password = "believes-this-is-encrypted",
            Pooling = false,
        });
        keyedFactory.EncryptionConfigured.Should().BeTrue();

        var act = keyedFactory.VerifyEncryptionEngagedOrThrow;
        var thrown = act.Should().Throw<InvalidOperationException>();
        thrown.WithMessage("*Encryption did NOT engage*");
        thrown.WithMessage("*PLAINTEXT*");
        // ADR-0063: the actionable hint names the maintained encryption bundle to reference.
        thrown.WithMessage("*SQLite3MC.PCLRaw.bundle*");
        thrown.Which.Message.Should().Contain(path.DbFile);
    }

    [Fact]
    public void A_genuinely_encrypted_file_passes_the_guard()
    {
        using var path = new TempDbPath();
        const string password = "correct horse battery staple";

        // A real encrypted store (the shipped SQLite3MC bundle DOES encrypt): the header is ciphertext, so the
        // guard must NOT fire — this is the no-false-positive case the whole feature rests on.
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Password = password,
            Pooling = false,
        });

        // Constructing the store runs migrations then the guard internally; it must succeed and round-trip.
        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        store.Append(Data(1));
        store.ReadFrom(0).Select(e => e.Payload).Should().Equal(Data(1).Payload);

        // And the guard is a no-op called again directly on a verified-encrypted file.
        factory.VerifyEncryptionEngagedOrThrow();
    }

    [Fact]
    public void The_guard_is_a_no_op_when_no_password_is_configured()
    {
        using var path = new TempDbPath();

        // No Password ⇒ nothing is claimed to be encrypted ⇒ the guard never inspects the header (a plaintext
        // file under no password is the consumer's explicit choice, handled by the ADR-0035 opt-in, not here).
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
        });
        using (var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator()))
            store.Append(Data(1));

        factory.EncryptionConfigured.Should().BeFalse();
        factory.VerifyEncryptionEngagedOrThrow(); // must not throw
    }

    [Fact]
    public void The_guard_is_a_no_op_for_an_in_memory_store()
    {
        // :memory: has no file to inspect; even with a password the guard short-circuits (and in-memory has no
        // page-level encryption anyway). Proves the guard never tries to open a non-existent file path.
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = ":memory:",
            Password = "ignored-for-memory",
            Pooling = false,
        });

        factory.VerifyEncryptionEngagedOrThrow(); // must not throw
    }
}
