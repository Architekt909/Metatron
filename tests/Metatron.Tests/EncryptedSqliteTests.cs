using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Microsoft.Data.Sqlite;

namespace Metatron.Tests;

/// <summary>
/// Encrypted substrate (Metatron ADR-0001): the SQLite3MultipleCiphers bundle encrypts at rest via the
/// <c>Password</c> keyword (ChaCha20 pinned explicitly — ADR-0063), a wrong/absent key fails to open, and the
/// extension-load hook works on an encrypted connection (proving encryption + <c>load_extension</c> coexist).
/// </summary>
public sealed class EncryptedSqliteTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int i) => new()
    {
        StreamId = "s",
        Kind = "k.v1",
        Payload = $$"""{"i":{{i}}}""",
        SchemaVersion = 1,
    };

    private static SqliteConnectionFactory Factory(string dbFile, string? password) =>
        new(new SqliteDatabaseOptions
        {
            DataSource = dbFile,
            Password = password,
            Pooling = false,
            // When a test deliberately reopens with no password (to exercise the wrong/absent-key translation
            // on an already-encrypted file), opt in to the plaintext-at-rest guard (ADR-0035) so the factory
            // doesn't fail closed first — the file IS encrypted, so the actual open still hits SQLITE_NOTADB.
            AllowUnencryptedAtRest = password is null,
        });

    [Fact]
    public void Encrypted_store_round_trips_with_the_correct_key()
    {
        using var path = new TempDbPath();
        const string password = "correct horse battery staple";

        using (var store = new SqliteEventStore(Factory(path.DbFile, password), new ManualClock(Origin), new MonotonicIdGenerator()))
        {
            store.Append(Data(1));
            store.Append(Data(2));
        }

        using var reopened = new SqliteEventStore(Factory(path.DbFile, password), new ManualClock(Origin), new MonotonicIdGenerator());
        reopened.ReadFrom(0).Select(e => e.Payload).Should().Equal("""{"i":1}""", """{"i":2}""");
    }

    [Fact]
    public void Opening_an_encrypted_store_without_the_key_fails()
    {
        using var path = new TempDbPath();
        const string password = "s3cret-passphrase";

        using (var store = new SqliteEventStore(Factory(path.DbFile, password), new ManualClock(Origin), new MonotonicIdGenerator()))
            store.Append(Data(1));

        // Opening an encrypted DB without a key must NOT leak the raw vendor "file is not a database"
        // (SQLITE_NOTADB); the library boundary fails closed with a message that says which option to set.
        var act = () => new SqliteEventStore(Factory(path.DbFile, password: null), new ManualClock(Origin), new MonotonicIdGenerator());
        var thrown = act.Should().Throw<InvalidOperationException>();
        thrown.WithMessage("*Could not open the Metatron database*").WithMessage("*set SqliteDatabaseOptions.Password*");
        thrown.WithInnerException<SqliteException>();
        thrown.Which.Message.Should().NotContain("file is not a database");
    }

    [Fact]
    public void Opening_an_encrypted_store_with_the_wrong_key_fails()
    {
        using var path = new TempDbPath();

        using (var store = new SqliteEventStore(Factory(path.DbFile, "right-key"), new ManualClock(Origin), new MonotonicIdGenerator()))
            store.Append(Data(1));

        // A wrong key yields an actionable message (naming the wrong password), not the raw SQLITE_NOTADB
        // "file is not a database".
        var act = () => new SqliteEventStore(Factory(path.DbFile, "wrong-key"), new ManualClock(Origin), new MonotonicIdGenerator());
        var thrown = act.Should().Throw<InvalidOperationException>();
        thrown.WithMessage("*Could not open the Metatron database*").WithMessage("*Password is wrong*");
        thrown.WithInnerException<SqliteException>();
        thrown.Which.Message.Should().NotContain("file is not a database");
    }

    [Fact]
    public void Extension_loading_is_enabled_through_the_hook_on_an_encrypted_connection()
    {
        using var path = new TempDbPath();
        SqliteConnection? hooked = null;

        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Password = "encrypted-and-extensible",
            Pooling = false,
            OnConnectionOpened = connection =>
            {
                // Enabling extensions must not throw on this bundle — it is the capability the encrypted substrate must prove.
                connection.EnableExtensions(true);
                hooked = connection;
            },
        });

        using var conn = factory.Open();

        hooked.Should().BeSameAs(conn);

        // The SQL load_extension() function is refused with "not authorized" unless loading was enabled on this
        // connection (SqliteConnection.LoadExtension would enable it for its own call, so it could not show what the
        // hook did). With the hook's enable in force the call reaches the OS loader, which fails on a missing file.
        using var load = conn.CreateCommand();
        load.CommandText = "SELECT load_extension('definitely-not-a-real-extension');";
        var act = () => load.ExecuteScalar();
        act.Should().Throw<SqliteException>()
            .Which.Message.Should().NotContain("not authorized", "the hook enabled extension loading on the encrypted connection");
    }
}
