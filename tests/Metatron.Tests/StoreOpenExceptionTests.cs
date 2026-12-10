using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Microsoft.Data.Sqlite;

namespace Metatron.Tests;

/// <summary>
/// The three open failures a consumer acts on (a wrong key or a file that is not a database, a path that cannot be
/// opened, a refused network share) reach the consumer as one type, <see cref="StoreOpenException"/>, with
/// the reason in <see cref="StoreOpenException.Failure"/>. Consumers used to tell a wrong key from a bad path from a
/// refused network share by matching message text or SQLite result codes, and the cannot-open case arrived as a raw
/// <see cref="SqliteException"/>.
/// </summary>
public sealed class StoreOpenExceptionTests
{
    private static readonly DateTimeOffset Origin = new(2026, 9, 28, 12, 0, 0, TimeSpan.Zero);

    private static SqliteEventStore Open(SqliteDatabaseOptions options) =>
        new(new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator());

    [Fact]
    public void A_wrong_key_is_reported_as_not_a_database_or_wrong_key_with_the_driver_error_inside()
    {
        using var path = new TempDbPath();
        using (Open(new SqliteDatabaseOptions { DataSource = path.DbFile, Password = "right", Pooling = false }))
        {
        }

        var reopen = () => Open(new SqliteDatabaseOptions { DataSource = path.DbFile, Password = "wrong", Pooling = false });

        var thrown = reopen.Should().Throw<StoreOpenException>().Which;
        thrown.Failure.Should().Be(StoreOpenFailure.NotADatabaseOrWrongKey);
        thrown.FileAccessCause.Should().Be(StoreFileAccessCause.NotDetermined);
        thrown.Message.Should().Contain(path.DbFile);
        thrown.InnerException.Should().BeOfType<SqliteException>();
    }

    [Fact]
    [Trait("Platform", "Windows")] // also runs on Windows at push: the store checks the file itself on Windows only
    public void A_directory_where_the_file_should_be_is_reported_as_cannot_open()
    {
        using var path = new TempDbPath();
        Directory.CreateDirectory(path.DbFile);
        try
        {
            var open = () => Open(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });

            var thrown = open.Should().Throw<StoreOpenException>().Which;
            thrown.Failure.Should().Be(StoreOpenFailure.CannotOpen);
            thrown.Message.Should().Contain(path.DbFile).And.Contain("could not be opened");

            // Windows refuses to open a directory as a file with ERROR_ACCESS_DENIED; that is not a missing permission
            // on a database file, so no cause is named (ADR-0098).
            thrown.FileAccessCause.Should().Be(StoreFileAccessCause.NotDetermined);
        }
        finally
        {
            Directory.Delete(path.DbFile); // TempDbPath removes files only
        }
    }

    [Fact]
    public void A_refused_network_share_is_reported_as_network_filesystem()
    {
        using var path = new TempDbPath();

        var open = () => new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            JournalMode = SqliteJournalMode.Wal,
            NetworkProbeForTests = _ => NetworkProbeResult.Network,
        });

        open.Should().Throw<StoreOpenException>().Which.Failure.Should().Be(StoreOpenFailure.NetworkFilesystem);
    }
}
