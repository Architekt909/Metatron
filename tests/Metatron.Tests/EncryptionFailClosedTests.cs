using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// ADR-0035 fail-closed encryption-at-rest. Metatron is headlined "encrypted at
/// rest", so a FILE-backed store opened with no <see cref="SqliteDatabaseOptions.Password"/> must REFUSE to
/// silently create a plaintext ledger; the consumer has to either supply a key or explicitly opt in to a
/// plaintext file via <see cref="SqliteDatabaseOptions.AllowUnencryptedAtRest"/>. An <c>:memory:</c> store
/// is exempt because it never persists.
/// </summary>
public sealed class EncryptionFailClosedTests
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
    public void File_backed_store_with_no_password_and_no_opt_in_is_refused_at_construction()
    {
        using var path = new TempDbPath();

        // The footgun: a consumer trusting the "encrypted at rest" branding omits the Password, which without the
        // guard would silently produce a plaintext file on disk. The factory fails closed instead.
        var act = () => new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Password = null,
            Pooling = false,
        });

        var thrown = act.Should().Throw<InvalidOperationException>();
        // The message must be actionable: name the file, name the risk, and name the exact option to set.
        thrown.WithMessage("*UNENCRYPTED*");
        thrown.WithMessage("*plaintext*");
        thrown.WithMessage("*SqliteDatabaseOptions.Password*");
        thrown.WithMessage("*SqliteDatabaseOptions.AllowUnencryptedAtRest = true*");
        thrown.Which.Message.Should().Contain(path.DbFile);

        // And NO database file may have been created — failing closed means nothing touched the disk.
        File.Exists(path.DbFile).Should().BeFalse();
    }

    [Fact]
    public void File_backed_store_with_empty_password_and_no_opt_in_is_also_refused()
    {
        using var path = new TempDbPath();

        // An empty string is not a passphrase: the factory sets no key for it, so it must be refused the same
        // as null — otherwise Password = "" would be a silent fail-open bypass of the guard.
        var act = () => new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Password = string.Empty,
            Pooling = false,
        });

        act.Should().Throw<InvalidOperationException>().WithMessage("*UNENCRYPTED*");
    }

    [Fact]
    public void File_backed_store_with_explicit_opt_in_opens_unencrypted()
    {
        using var path = new TempDbPath();

        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Password = null,
            Pooling = false,
            AllowUnencryptedAtRest = true, // explicit acknowledgement — plaintext file is intended
        });

        using (var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator()))
        {
            store.Append(Data(1));
            store.ReadFrom(0).Select(e => e.Payload).Should().Equal("""{"i":1}""");
        }

        // The opt-in really produced a plaintext file: page 1 starts with SQLite's cleartext magic header.
        var header = new byte[16];
        using (var file = new FileStream(path.DbFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            file.ReadExactly(header);
        header.Should().Equal("SQLite format 3\0"u8.ToArray(), "an unencrypted database starts with the cleartext magic");
    }

    [Fact]
    public void File_backed_store_with_a_password_opens_without_the_opt_in()
    {
        using var path = new TempDbPath();

        // A supplied passphrase means the file IS encrypted, so the guard never trips even with the opt-in
        // left at its safe default.
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Password = "correct horse battery staple",
            Pooling = false,
        });

        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        store.Append(Data(1));
        store.ReadFrom(0).Select(e => e.Payload).Should().Equal("""{"i":1}""");
    }

    [Fact]
    public void In_memory_store_with_no_password_is_exempt()
    {
        // :memory: never persists, so there is nothing at rest to expose — it opens with no Password and no
        // opt-in. (Reads route through the writer connection for :memory:, per the store's contract.)
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = ":memory:",
            Password = null,
            Pooling = false,
        });

        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        store.Append(Data(1));
        store.ReadFrom(0).Select(e => e.Payload).Should().Equal("""{"i":1}""");
    }

    [Theory]
    [InlineData(":memory:")]
    [InlineData("file::memory:")]
    [InlineData("file::memory:?cache=shared")]
    public void Recognized_in_memory_forms_are_exempt_from_the_guard(string dataSource)
    {
        // The guard exempts only the forms SQLite itself opens as memory; constructing the factory for any of them
        // must not throw the unencrypted-at-rest refusal. A shared cache is spelled as a URI: the bare
        // ":memory:?cache=shared" is a file name to SQLite, which InMemoryDataSourceTests pins as refused.
        SqliteConnectionFactory.IsInMemory(dataSource).Should().BeTrue();

        var act = () => new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = dataSource,
            Password = null,
            Pooling = false,
        });

        act.Should().NotThrow();
    }

    [Fact]
    public void A_path_named_like_memory_is_still_treated_as_a_file_and_refused()
    {
        // Defense against a too-loose match: a real file whose name merely contains "memory" is NOT in-memory
        // and must still be guarded, so the substring can never be a bypass.
        var sneaky = Path.Combine(Path.GetTempPath(), "memory-but-a-real-file.db");
        SqliteConnectionFactory.IsInMemory(sneaky).Should().BeFalse();

        var act = () => new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = sneaky,
            Password = null,
            Pooling = false,
        });

        act.Should().Throw<InvalidOperationException>().WithMessage("*UNENCRYPTED*");
    }
}
