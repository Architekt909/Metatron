using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Durable replication, restore from a replica and re-key reach the database's files themselves, by name: the
/// database, its <c>-wal</c> and its <c>-shm</c>, each built from the configured data source. A SQLite <c>file:</c> URI
/// names its file only once SQLite decodes it, so read as a path it names another file, or none. Before these refusals
/// a replicating store with a URI data source shipped the base, found no <c>-wal</c> at the URI "path", and reported
/// every event durable while the replica held the base alone (ADR-0030 forbids that overstatement). Each operation
/// now refuses a URI up front, before it touches any file, and says to give the plain path.
/// </summary>
public sealed class ReplicationDataSourceTests
{
    private static readonly DateTimeOffset Origin = new(2026, 9, 28, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_replicating_store_refuses_a_file_uri_data_source_and_names_the_fix(bool encrypted)
    {
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions
        {
            DataSource = SqliteCipherPin.FileUri(path.DbFile),
            Password = encrypted ? "uri-pw" : null,
            AllowUnencryptedAtRest = !encrypted,
            Pooling = false,
            ReplicationSink = new InMemoryReplicationSink(),
        };

        var construct = () => new SqliteConnectionFactory(options);

        construct.Should().Throw<ArgumentException>()
            .WithMessage("Durable replication*needs*DataSource to be a plain file path*'file:' URI*Give the database's plain path*");
        File.Exists(path.DbFile).Should().BeFalse("the refusal comes before any file is opened or created");
    }

    [Fact]
    public void A_data_source_that_starts_with_the_scheme_in_capitals_is_a_file_name_and_is_not_refused()
    {
        // SQLite reads only the lower-case "file:" as a URI (FileNamedDataSource.IsSqliteUri); "FILE:" starts a file name.
        // The network-filesystem probe is pinned to Local, as in the test below.
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions
        {
            DataSource = "FILE:" + SqliteCipherPin.FileUri(path.DbFile)[FileNamedDataSource.UriScheme.Length..],
            AllowUnencryptedAtRest = true,
            Pooling = false,
            ReplicationSink = new InMemoryReplicationSink(),
            NetworkProbeForTests = _ => NetworkProbeResult.Local,
        };

        var construct = () => new SqliteConnectionFactory(options);

        construct.Should().NotThrow();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_file_uri_data_source_still_opens_a_store_that_does_not_replicate(bool encrypted)
    {
        // The refusal belongs to the operations that name the files themselves; SQLite alone opens a URI correctly.
        // The network-filesystem probe is pinned to Local: it reads a URI as a path relative to the working directory
        // (MEASURED under WSL: a /tmp store was refused because the test ran from a 9p mount), which is not what this
        // test is about.
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = SqliteCipherPin.FileUri(path.DbFile),
            Password = encrypted ? "uri-pw" : null,
            AllowUnencryptedAtRest = !encrypted,
            Pooling = false,
            NetworkProbeForTests = _ => NetworkProbeResult.Local,
        });

        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        store.Append(Event(1));

        store.ReadFrom(0).Should().ContainSingle();
        File.Exists(path.DbFile).Should().BeTrue("SQLite decoded the URI to the plain path");
    }

    [Fact]
    public async Task Restore_refuses_a_file_uri_data_source_before_it_writes_a_file()
    {
        // Restore writes the base as "<DataSource>" and the frames as "<DataSource>-wal", then opens the store through
        // SQLite. With a URI, the files would land at the URI read as a path while SQLite opened the decoded one.
        using var path = new TempDbPath();
        var sink = new InMemoryReplicationSink();
        await sink.PutBaseAsync("00000000000000000001", new MemoryStream(new byte[4096]));

        var restore = () => SqliteEventStore.RestoreFromArchiveAsync(new SqliteDatabaseOptions
        {
            DataSource = SqliteCipherPin.FileUri(path.DbFile),
            Password = "uri-pw",
            Pooling = false,
            ReplicationSink = sink,
        });

        await restore.Should().ThrowAsync<ArgumentException>()
            .WithMessage("RestoreFromArchiveAsync needs*DataSource to be a plain file path*'file:' URI*");
        File.Exists(path.DbFile).Should().BeFalse("nothing was written");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rekey_refuses_a_file_uri_source_or_target_before_it_touches_a_file(bool uriIsTarget)
    {
        // Re-key builds the target beside "<DataSource>" and deletes the stale "<DataSource>-wal" and "-shm" after the
        // swap; the source is checked for existence by the same path. A URI would put the re-keyed ledger, and those
        // deletions, somewhere SQLite never looks.
        using var source = new TempDbPath();
        using var target = new TempDbPath();
        var sourceSpelling = uriIsTarget ? source.DbFile : SqliteCipherPin.FileUri(source.DbFile);
        var targetSpelling = uriIsTarget ? SqliteCipherPin.FileUri(target.DbFile) : target.DbFile;

        var rekey = () => SqliteEventStore.RekeyAsync(new SqliteRekeyRequest
        {
            Source = new SqliteDatabaseOptions { DataSource = sourceSpelling, Password = "old-pw" },
            Target = new SqliteDatabaseOptions { DataSource = targetSpelling, Password = "new-pw" },
        }, new ManualClock(Origin), new MonotonicIdGenerator());

        await rekey.Should().ThrowAsync<ArgumentException>()
            .WithMessage($"RekeyAsync needs*{(uriIsTarget ? "Target" : "Source")}.DataSource to be a plain file path*'file:' URI*");
        File.Exists(target.DbFile).Should().BeFalse("no target was built");
    }

    private static EventData Event(int n) => new()
    {
        StreamId = "s",
        Kind = "uri.source.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
    };
}
