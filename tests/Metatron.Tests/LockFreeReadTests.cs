using System.Runtime.Versioning;
using Metatron.Sqlite;
using Metatron.Tests.Fakes;
using Microsoft.Data.Sqlite;

namespace Metatron.Tests;

/// <summary>
/// The one open behind every read the store's refused-access check and the inspector make of a database's bytes
/// (<see cref="LockFreeRead"/>). It shares the file as SQLite does and takes no lock of its own, so a writer's commit
/// never fails because the file is open for reading; and it fails the way a <see cref="FileStream"/> opened by path
/// fails, so each caller keeps its classification of a missing file, a denied one and any other refusal.
/// </summary>
// Tagged Windows so the PC's Windows-only pass at push runs the Windows branch of LockFreeRead too; the peer runs the
// Unix cases, which skip on Windows with a reason.
[Trait("Platform", "Windows")]
public sealed class LockFreeReadTests
{
    // The 16-byte SQLite file header every plaintext database starts with.
    private static readonly byte[] SqliteMagic = "SQLite format 3\0"u8.ToArray();

    [Fact]
    public void A_writer_commits_while_the_file_is_open_for_reading()
    {
        // MEASURED on macOS 26 before the fix: while a FileStream opened by path held .NET's flock(LOCK_SH), a
        // rollback-journal writer's BEGIN IMMEDIATE failed with SQLITE_BUSY "database is locked", from this process and
        // from another (the sqlite3 shell). The writer is a connection in this process, and it commits and closes before
        // the read's descriptor closes: on Linux and macOS that close releases every fcntl lock this process holds on the
        // file (ADR-0096), and by then the writer holds none.
        using var db = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = db.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            JournalMode = SqliteJournalMode.Delete,
            // SQLite waits this long for a lock before it answers SQLITE_BUSY, and the command below retries for at most
            // its own timeout, so a regression fails in seconds rather than after the 30-second default.
            BusyTimeoutMs = 1000,
        });
        SqliteRaw.Exec(factory, "CREATE TABLE writer_rows (n INTEGER NOT NULL);");

        using (var read = LockFreeRead.Open(db.DbFile, bufferSize: 0, FileOptions.None))
        {
            using (var writer = factory.Open())
            {
                // BEGIN IMMEDIATE takes RESERVED, and COMMIT takes PENDING and EXCLUSIVE: every write lock a
                // rollback-journal commit needs.
                var commit = () => Exec(writer, "BEGIN IMMEDIATE; INSERT INTO writer_rows (n) VALUES (1); COMMIT;");
                commit.Should().NotThrow("an open read never stands in the way of a writer's commit");
            }

            var header = new byte[SqliteMagic.Length];
            read.ReadExactly(header);
            header.Should().Equal(SqliteMagic, "the open reads the database's bytes");
        }

        SqliteRaw.PragmaInt64(factory, "SELECT count(*) FROM writer_rows;").Should().Be(1, "the writer's row is committed");
    }

    [SkippableFact]
    public void The_open_takes_no_flock_so_an_exclusive_open_of_the_same_file_succeeds()
    {
        // The test above can fail only on macOS, where flock and SQLite's fcntl locks conflict; on Linux they are
        // independent, so a FileStream's flock would pass it there. This one fails on Linux too. .NET opens a FileStream
        // by path with FileShare.None by taking flock(LOCK_EX | LOCK_NB), and with any other share by taking
        // flock(LOCK_SH | LOCK_NB) (SafeFileHandle.Unix.cs, Init, .NET 10). Two flocks on separate opens of one file
        // conflict even within one process, so while a read opened the old way holds its shared flock, the exclusive open
        // throws "being used by another process". A read that takes no flock lets it open.
        Skip.If(OperatingSystem.IsWindows(), "flock exists only on Linux and macOS; on Windows the read's share mode is the check.");

        using var folder = new TempDirectory("metatron-lockfreeread-", create: true);
        var file = Path.Combine(folder.Path, "events.db");
        File.WriteAllBytes(file, SqliteMagic);

        using var read = LockFreeRead.Open(file, bufferSize: 0, FileOptions.None);
        var exclusive = () =>
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        };

        exclusive.Should().NotThrow("the read holds no flock for the exclusive open to meet");
    }

    [SkippableFact]
    public void A_name_too_long_for_the_file_system_is_reported_as_a_path_too_long()
    {
        // 300 characters is over the 255 bytes a file name may have (NAME_MAX), so open(2) fails with ENAMETOOLONG, which
        // a FileStream opened by path reports as PathTooLongException.
        Skip.If(OperatingSystem.IsWindows(),
            "On Windows the read is a FileStream itself, which reports this name as an IOException (ERROR_INVALID_NAME).");

        using var folder = new TempDirectory("metatron-lockfreeread-", create: true);
        var tooLong = Path.Combine(folder.Path, new string('n', 300));

        var open = () => LockFreeRead.Open(tooLong, bufferSize: 0, FileOptions.None);

        open.Should().Throw<PathTooLongException>().Which.Message.Should().Contain(tooLong);
    }

    [Fact]
    public void A_missing_file_is_reported_as_not_found()
    {
        using var folder = new TempDirectory("metatron-lockfreeread-", create: true);
        var missing = Path.Combine(folder.Path, "missing.db");

        var open = () => LockFreeRead.Open(missing, bufferSize: 0, FileOptions.None);

        open.Should().Throw<FileNotFoundException>().Which.Message.Should().Contain(missing);
    }

    [Fact]
    public void A_file_in_a_missing_folder_is_reported_as_a_missing_path()
    {
        using var folder = new TempDirectory("metatron-lockfreeread-", create: true);
        var missing = Path.Combine(folder.Path, "no-such-folder", "events.db");

        var open = () => LockFreeRead.Open(missing, bufferSize: 0, FileOptions.None);

        open.Should().Throw<DirectoryNotFoundException>().Which.Message.Should().Contain(missing);
    }

    [Fact]
    public void A_path_through_a_file_is_reported_as_a_missing_path()
    {
        // open(2) fails with ENOTDIR; Windows reports the same path as not found.
        using var folder = new TempDirectory("metatron-lockfreeread-", create: true);
        var file = Path.Combine(folder.Path, "events.db");
        File.WriteAllBytes(file, SqliteMagic);
        var throughTheFile = Path.Combine(file, "events.db");

        var open = () => LockFreeRead.Open(throughTheFile, bufferSize: 0, FileOptions.None);

        open.Should().Throw<DirectoryNotFoundException>().Which.Message.Should().Contain(throughTheFile);
    }

    [Fact]
    public void A_folder_is_refused_as_a_file()
    {
        // FileStream refuses a folder with UnauthorizedAccessException on every system; open(2) would open it.
        using var folder = new TempDirectory("metatron-lockfreeread-", create: true);

        var open = () => LockFreeRead.Open(folder.Path, bufferSize: 0, FileOptions.None);

        open.Should().Throw<UnauthorizedAccessException>().Which.Message.Should().Contain(folder.Path);
    }

    [SkippableFact]
    [UnsupportedOSPlatform("windows")] // skips on Windows, so the Unix file-mode calls are never reached there
    public void A_file_this_process_may_not_read_is_reported_as_denied()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix file modes do not exist on Windows; its denied open is FileStream's own.");

        using var folder = new TempDirectory("metatron-lockfreeread-", create: true);
        var file = Path.Combine(folder.Path, "events.db");
        File.WriteAllBytes(file, SqliteMagic);
        File.SetUnixFileMode(file, UnixFileMode.None);
        try
        {
            // A process with the privilege to ignore file modes (root) reads the file anyway: nothing to observe.
            Skip.If(Environment.IsPrivilegedProcess, "This process may read a file with no permissions (it runs as root).");

            var open = () => LockFreeRead.Open(file, bufferSize: 0, FileOptions.None);

            open.Should().Throw<UnauthorizedAccessException>().Which.Message.Should().Contain(file);
        }
        finally
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [SkippableFact]
    [UnsupportedOSPlatform("windows")] // skips on Windows, where making a symbolic link needs a privilege a test lacks
    public void Any_other_refusal_is_an_io_error_in_the_systems_words()
    {
        Skip.If(OperatingSystem.IsWindows(), "A symbolic link loop needs a privilege on Windows; its refusal is FileStream's own there.");

        // Two links naming each other: open(2) fails with ELOOP, which is neither missing nor denied.
        using var folder = new TempDirectory("metatron-lockfreeread-", create: true);
        var first = Path.Combine(folder.Path, "first.db");
        var second = Path.Combine(folder.Path, "second.db");
        File.CreateSymbolicLink(first, second);
        File.CreateSymbolicLink(second, first);

        var open = () => LockFreeRead.Open(first, bufferSize: 0, FileOptions.None);

        var thrown = open.Should().Throw<IOException>().Which;
        thrown.Should().NotBeAssignableTo<FileNotFoundException>().And.NotBeAssignableTo<DirectoryNotFoundException>();
        thrown.Message.Should().Contain(first).And.ContainEquivalentOf("symbolic links", "the system's own words name the cause");
    }

    private static void Exec(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 5;
        command.ExecuteNonQuery();
    }
}
