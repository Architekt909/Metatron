using Metatron.Sqlite;
using Metatron.Testing;

namespace Metatron.Tests;

/// <summary>
/// The in-memory data-source forms the store accepts, through the public open path. SQLite gives the name
/// <c>:memory:</c> its special meaning only when it is the whole filename, or the path of a <c>file:</c> URI
/// (sqlite.org, "In-Memory Databases"); any other text around it names a file on disk. The store and the factory
/// must agree on which forms are in memory: a form the store treats as a file while the factory treats it as memory
/// breaks every read, and a form the factory treats as memory while SQLite writes a file skips the encryption guard.
/// </summary>
public sealed class InMemoryDataSourceTests
{
    private static readonly DateTimeOffset Origin = new(2026, 9, 27, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int n) => new()
    {
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
    };

    [Fact]
    public void A_file_uri_memory_store_reads_back_what_it_appended()
    {
        // `file::memory:` is SQLite's URI spelling of a private in-memory database: every new connection to it is a
        // new, empty database. Reads must therefore share the writer's connection, exactly as for `:memory:`.
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = "file::memory:" });
        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());

        store.Append(Data(1));
        store.Append(Data(2));

        store.ReadFrom(0).Select(e => e.Payload).Should().Equal("""{"n":1}""", """{"n":2}""");
        store.LastSequence.Should().Be(2);
        store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    // Each of these looks like an in-memory database but names a file: SQLite matches `:memory:` exactly and
    // case-sensitively, and Microsoft.Data.Sqlite treats a data source as a URI only when it starts with the
    // lower-case `file:` scheme. So `:memory:?cache=shared` (no scheme) is a relative file name, and so are the
    // wrong-case and suffixed spellings.
    [Theory]
    [InlineData(":memory:?cache=shared")]
    [InlineData(":MEMORY:")]
    [InlineData("FILE::memory:")]
    [InlineData("file::MEMORY:")]
    [InlineData("file::memory:extra")]
    public void A_memory_data_source_never_leaves_a_plaintext_file_on_disk(string dataSource)
    {
        // SQLite opens every one of these as a file in the working directory. With no password that file would hold
        // every payload in plaintext, so the store must refuse it as an unencrypted file, not wave it through as an
        // in-memory database.
        var onDisk = Path.Combine(Environment.CurrentDirectory, dataSource);

        try
        {
            var refusal = Record.Exception(() =>
            {
                var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dataSource, Pooling = false });
                using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
                store.Append(Data(1));
            });

            File.Exists(onDisk).Should().BeFalse("an unencrypted database file must never be written for this data source");
            refusal.Should().BeOfType<InvalidOperationException>(
                    "the encrypted-at-rest guard must refuse it before SQLite opens it (got: {0})", refusal?.Message)
                .Which.Message.Should().Contain("UNENCRYPTED", "the encrypted-at-rest guard refuses it as a plaintext file");
        }
        finally
        {
            foreach (var file in new[] { onDisk, onDisk + "-wal", onDisk + "-shm", onDisk + "-journal" })
            {
                if (File.Exists(file))
                    File.Delete(file);
            }
        }
    }
}
