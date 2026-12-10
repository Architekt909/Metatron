using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Microsoft.Data.Sqlite;

namespace Metatron.Tests;

/// <summary>
/// ADR-0098: the cause of a refused file access is a value, <see cref="StoreFileAccessCause"/>, on
/// <see cref="StoreOpenException.FileAccessCause"/> and <see cref="StoreFileAccessException.Cause"/>. A cause is named
/// only from an error the operating system gave the store's own open or read of the file, which the store attempts on
/// Windows alone. These tests pin both halves: a denied permission is named where Windows reports it, and a failure with
/// no such evidence (a missing directory, a file that is not a database, real damage in a file that reads cleanly, and
/// every refusal on Linux and macOS) is never called a lock or a permission. The lock cases are in
/// <see cref="LockedFileReadTests"/>. Every test enters through the store's constructor or <see cref="IEventLog"/>.
/// </summary>
public sealed class StoreFileAccessCauseTests
{
    private static readonly DateTimeOffset Origin = new(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);

    // SQLITE_CORRUPT (sqlite.org/rescode.html): "database disk image is malformed".
    private const int SqliteCorrupt = 11;

    private static SqliteDatabaseOptions Options(string dbFile) => new()
    {
        DataSource = dbFile,
        AllowUnencryptedAtRest = true,
        // Pooling off, so every read opens a fresh connection and must open and read the file.
        Pooling = false,
    };

    private static SqliteEventStore Open(string dbFile) =>
        new(new SqliteConnectionFactory(Options(dbFile)), new ManualClock(Origin), new MonotonicIdGenerator());

    private static EventData Event(int i) => new()
    {
        StreamId = "s",
        Kind = "cause.v1",
        Payload = $$"""{"i":{{i}},"text":"{{new string((char)('a' + (i % 26)), 200)}}"}""",
        SchemaVersion = 1,
    };

    // Writes enough events to fill many pages, then disposes the store: the last connection checkpoints the write-ahead
    // log into the database file, so every page lies in the file itself.
    private static void Seed(string dbFile)
    {
        using var store = Open(dbFile);
        for (var i = 0; i < 150; i++)
            store.Append(Event(i));
    }

    [SkippableFact]
    [Trait("Platform", "Windows")] // Windows-only branch: `scripts/test-full.cs --windows-only` runs it on Windows
    [SupportedOSPlatform("windows")] // skips elsewhere, so the access-control calls are reached only on Windows
    public void A_file_this_process_may_not_read_is_reported_as_permission_denied_on_windows()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The store names a cause only from Windows' own error (ADR-0098).");

        using var path = new TempDbPath();
        Seed(path.DbFile);
        using var store = Open(path.DbFile);

        using (DenyRead(path.DbFile))
        {
            // At open: SQLite's win32 layer reports only SQLITE_CANTOPEN; the store's own open of the file gets
            // ERROR_ACCESS_DENIED and names it.
            var open = () => Open(path.DbFile);

            var thrown = open.Should().Throw<StoreOpenException>().Which;
            thrown.Failure.Should().Be(StoreOpenFailure.CannotOpen);
            thrown.FileAccessCause.Should().Be(StoreFileAccessCause.PermissionDenied);
            thrown.Message.Should().Contain(path.DbFile).And.Contain("not allowed to read").And.NotContain("locked");

            // After open: the store's writer kept the access it was granted, but a read opens a connection of its own and
            // is refused in the same way. That read reports the open failure it met, as it always has, with the cause.
            var read = () => store.ReadFrom(0);

            read.Should().Throw<StoreOpenException>().Which.FileAccessCause.Should().Be(StoreFileAccessCause.PermissionDenied);
        }

        store.ReadFrom(0).Should().HaveCount(150);
    }

    [SkippableFact]
    [UnsupportedOSPlatform("windows")] // skips on Windows, so the Unix file-mode calls are never reached there
    [Trait("Category", "Release")] // 25 s on the Mac, suite of 2026-11-09
    public void A_file_this_process_may_not_read_is_not_given_a_cause_on_linux_or_macos()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows reports the cause; see the test above.");

        using var path = new TempDbPath();
        Seed(path.DbFile);
        File.SetUnixFileMode(path.DbFile, UnixFileMode.None);
        try
        {
            // A process with the privilege to ignore file modes (root) reads the file anyway: nothing to observe.
            Skip.If(CanOpen(path.DbFile), "This process may read a file with no permissions (it runs as root).");

            // The store never opens its own database file on Linux or macOS (closing that handle would release the
            // locks its connections hold, ADR-0096), so it has no evidence of why SQLite could not open it.
            var open = () => Open(path.DbFile);

            var thrown = open.Should().Throw<StoreOpenException>().Which;
            thrown.Failure.Should().Be(StoreOpenFailure.CannotOpen);
            thrown.FileAccessCause.Should().Be(StoreFileAccessCause.NotDetermined);
        }
        finally
        {
            File.SetUnixFileMode(path.DbFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    [Trait("Platform", "Windows")] // also runs on Windows at push: the store checks the file itself on Windows only
    public void A_missing_directory_is_cannot_open_with_no_cause()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"metatron-missing-{Guid.NewGuid():N}", "events.db");

        var open = () => Open(missing);

        var thrown = open.Should().Throw<StoreOpenException>().Which;
        thrown.Failure.Should().Be(StoreOpenFailure.CannotOpen);
        thrown.FileAccessCause.Should().Be(StoreFileAccessCause.NotDetermined);
        thrown.Message.Should().Contain("could not be opened");
    }

    [Fact]
    [Trait("Platform", "Windows")] // also runs on Windows at push: the store checks the file itself on Windows only
    public void A_file_that_is_not_a_database_is_not_called_a_refused_access()
    {
        using var path = new TempDbPath();
        File.WriteAllBytes(path.DbFile, Enumerable.Repeat((byte)0x5A, 8192).ToArray());

        var open = () => Open(path.DbFile);

        var thrown = open.Should().Throw<StoreOpenException>().Which;
        thrown.Failure.Should().Be(StoreOpenFailure.NotADatabaseOrWrongKey);
        thrown.FileAccessCause.Should().Be(StoreFileAccessCause.NotDetermined);
    }

    [Fact]
    [Trait("Platform", "Windows")] // also runs on Windows at push: the store checks the file itself on Windows only
    [Trait("Category", "Release")] // 11 s on the Mac, suite of 2026-11-09
    public void Real_damage_in_a_file_that_reads_cleanly_stays_corruption_not_a_refused_access()
    {
        using var path = new TempDbPath();
        Seed(path.DbFile);
        using var store = Open(path.DbFile);

        // Overwrite every page after the first (the schema stays intact, so the read finds the events table and then
        // meets pages that are not b-tree pages). Every byte of the file still reads, so on Windows the store's own read
        // finds nothing refused, and SQLite's verdict must stand.
        Damage(path.DbFile);

        var read = () => store.ReadFrom(0);

        read.Should().Throw<SqliteException>().Which.SqliteErrorCode.Should().Be(SqliteCorrupt);
    }

    // Overwrites the database from page 2 to the end with bytes no page can start with, through a handle that shares
    // reading and writing with the store's own.
    private static void Damage(string dbFile)
    {
        using var file = new FileStream(dbFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        const int pageSize = 4096; // SQLite's default page size, which the store keeps
        file.Length.Should().BeGreaterThan(2 * pageSize, "the seeded events must fill pages past page 1");
        file.Position = pageSize;
        file.Write(Enumerable.Repeat((byte)0xFF, (int)(file.Length - pageSize)).ToArray());
    }

    private static bool CanOpen(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Adds an access-control entry that denies this account the right to read the file's data, until disposed. The
    // file's owner keeps the right to change its access control, so the entry can always be removed again.
    [SupportedOSPlatform("windows")]
    private static AccessDenial DenyRead(string file)
    {
        var info = new FileInfo(file);
        var account = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("The current Windows account has no security identifier.");
        var rule = new FileSystemAccessRule(account, FileSystemRights.ReadData, AccessControlType.Deny);
        var security = info.GetAccessControl();
        security.AddAccessRule(rule);
        info.SetAccessControl(security);
        return new AccessDenial(info, rule);
    }

    [SupportedOSPlatform("windows")]
    private sealed class AccessDenial(FileInfo file, FileSystemAccessRule rule) : IDisposable
    {
        public void Dispose()
        {
            var security = file.GetAccessControl();
            security.RemoveAccessRule(rule);
            file.SetAccessControl(security);
        }
    }
}
