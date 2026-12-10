using System.Globalization;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Microsoft.Data.Sqlite;

namespace Metatron.Tests;

/// <summary>
/// ADR-0096: an unencrypted file-backed store opens through SQLite's own operating-system VFS (<c>win32</c> or
/// <c>unix</c>), not SQLite3MultipleCiphers' wrapper around it, which drops read errors. Another connection to the same
/// file may still use the wrapper (a process on an older Metatron, the consumer's own SQLite code), so the two layers
/// must share one lock protocol, one WAL index and the same bytes. These run on every operating system: the Windows push
/// runs them through the trait below, and the Linux and macOS peers run the whole suite. There they prove the
/// <c>unix</c> name matches the VFS the bundle wraps, since a mismatched layer would not see the other's write-ahead log
/// or its write lock.
/// </summary>
[Trait("Platform", "Windows")] // expects "win32" on Windows and "unix" elsewhere: each machine checks its own arm
public sealed class OsVfsTests
{
    // SQLite's own VFS on this operating system, the default each registers (https://sqlite.org/vfs.html).
    private static string OwnVfs => OperatingSystem.IsWindows() ? "win32" : "unix";

    private static readonly DateTimeOffset Origin = new(2026, 9, 28, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int n) => new()
    {
        StreamId = "s",
        Kind = "vfs.n.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
    };

    [Fact]
    public void An_unkeyed_file_store_opens_through_the_operating_systems_vfs_and_a_keyed_one_through_the_cipher()
    {
        using var plain = new TempDbPath();
        using var keyed = new TempDbPath();

        // Nothing sits between SQLite and the operating system for an unkeyed file: the cipher's VFS drops read errors.
        VfsOf(new SqliteDatabaseOptions { DataSource = plain.DbFile, AllowUnencryptedAtRest = true, Pooling = false })
            .Should().Be(OwnVfs);

        // A keyed file must keep SQLite3MultipleCiphers' VFS, which decrypts; the name below it is the VFS it wraps, the
        // one the unkeyed store names, so both layers run the same locking code on the same file.
        VfsOf(new SqliteDatabaseOptions { DataSource = keyed.DbFile, Password = "vfs-pw", Pooling = false })
            .Should().Contain("multipleciphers").And.EndWith("/" + OwnVfs);

        // An in-memory database has no file for a VFS to serve, so the factory names none for it.
        using var memory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = ":memory:", Pooling = false }).Open();
        new SqliteConnectionStringBuilder(memory.ConnectionString).Vfs.Should().BeNullOrEmpty();
    }

    [Fact]
    public void A_store_on_the_os_vfs_and_a_connection_through_the_ciphers_vfs_share_the_wal_and_the_write_lock()
    {
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            AllowUnencryptedAtRest = true,
            Pooling = false,
            BusyTimeoutMs = 0, // SQLite's native busy handler gives up at once
            OnConnectionOpened = connection => connection.DefaultTimeout = 1, // and the managed retry after one second
        };
        using var store = new SqliteEventStore(new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator());
        store.Append(Data(1));

        // A plain connection with no VFS named opens through the bundle's default: SQLite3MultipleCiphers' wrapper.
        using var wrapped = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = path.DbFile, Pooling = false, DefaultTimeout = 1 }.ToString());
        wrapped.Open();

        // The event is committed only to the write-ahead log (the store is open, so nothing has checkpointed it). The
        // wrapped connection finds it there only through the WAL index the store maintains in the -shm file.
        new FileInfo(path.DbFile + "-wal").Length.Should().BePositive("the append is still in the write-ahead log");
        EventCount(wrapped).Should().Be(1);

        // The write lock is one lock: while the wrapped connection holds it, the store cannot append.
        using (var hold = wrapped.BeginTransaction(deferred: false))
        {
            var blocked = () => store.Append(Data(2));
            blocked.Should().Throw<StoreBusyException>("both layers take the same lock on the same file");
            hold.Rollback();
        }

        store.Append(Data(2));
        EventCount(wrapped).Should().Be(2, "a frame the store's VFS writes is read through the wrapper");

        // And the other way: a row the wrapped connection commits is read by the store through its own VFS.
        using (var insert = wrapped.CreateCommand())
        {
            // A bare row in the events table's first-migration columns: enough to show the store reads the frame the
            // wrapper wrote. It carries no chain hash, which the read path does not check.
            insert.CommandText =
                "INSERT INTO events (id, occurred_at, stream_id, kind, payload, schema_version) " +
                "VALUES ('wrapped-row', $at, 's', 'vfs.wrapped.v1', '{}', 1);";
            insert.Parameters.AddWithValue("$at", Origin.ToString("O", CultureInfo.InvariantCulture));
            insert.ExecuteNonQuery();
        }

        store.ReadFrom(0).Select(e => e.Kind).Should().Equal("vfs.n.v1", "vfs.n.v1", "vfs.wrapped.v1");
    }

    // The VFS SQLite runs the factory's connections on, asked of SQLite, not read back from the connection string.
    private static string VfsOf(SqliteDatabaseOptions options)
    {
        using var connection = new SqliteConnectionFactory(options).Open();
        return SqliteVfsName.Of(connection);
    }

    private static long EventCount(SqliteConnection connection)
    {
        using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM events;";
        return Convert.ToInt64(count.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
