using System.Runtime.Versioning;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// ADR-0096: Windows DOS device paths (<c>\\?\</c> and <c>\\.\</c>) as a store's data source, end to end, with the
/// default options (a write-ahead log). A keyed store's data source becomes a SQLite filename URI (the ADR-0063 cipher
/// pin); before the fix a device path became <c>file://%3F/...</c>, which SQLite refuses ("invalid uri authority: %3F").
/// An unkeyed store keeps the raw path and names its VFS separately, so it never needed a URI. The network guard
/// (ADR-0028) refuses the write-ahead log on a UNC path; a device path to a local drive is not one. Each shape must
/// open, round-trip, and write the file the plain path names, or be refused before anything is written.
/// </summary>
[Trait("Platform", "Windows")] // has a Windows-only branch: `scripts/test-full.cs --windows-only` runs this set on Windows
public sealed class WindowsDataSourceShapeTests
{
    private static readonly DateTimeOffset Origin = new(2026, 9, 28, 12, 0, 0, TimeSpan.Zero);

    private const string WindowsOnly = "Device, verbatim and UNC paths exist only on Windows.";

    [SkippableTheory]
    [InlineData(@"\\?\", "device-path-pw")]
    [InlineData(@"\\.\", "device-path-pw")]
    [InlineData(@"\\?\", null)]
    [InlineData(@"\\.\", null)]
    public void A_store_at_a_device_path_to_a_local_drive_opens_with_the_default_options_and_writes_the_file_the_plain_path_names(
        string prefix, string? password)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), WindowsOnly);

        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions
        {
            DataSource = prefix + Path.GetFullPath(path.DbFile),
            Password = password,
            AllowUnencryptedAtRest = password is null,
            Pooling = false,
        };
        options.JournalMode.Should().Be(SqliteJournalMode.Wal, "the default journal mode is the one this proves");
        var factory = new SqliteConnectionFactory(options);

        using (var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator()))
        {
            store.Append(new EventData { StreamId = "s", Kind = "shape.v1", Payload = """{"n":1}""", SchemaVersion = 1 });
            File.Exists(path.DbFile + "-wal").Should().BeTrue("the store runs a write-ahead log beside the plain path's file");
        }

        File.Exists(path.DbFile).Should().BeTrue("the device path names the same file as the plain path");

        using var reopened = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        reopened.ReadFrom(0).Select(e => e.Payload).Should().Equal("""{"n":1}""");
    }

    [SkippableTheory]
    [InlineData(@"\\example.invalid\share\events.db", "device-path-pw")]
    [InlineData(@"\\example.invalid\share\events.db", null)]
    [InlineData(@"\\?\UNC\example.invalid\share\events.db", "device-path-pw")]
    [InlineData(@"\\?\UNC\example.invalid\share\events.db", null)]
    public void A_store_at_a_unc_path_is_refused_the_write_ahead_log_with_the_default_options(string dataSource, string? password)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), WindowsOnly);

        // The guard decides from the path alone, before any connection opens, so the share need not exist.
        var open = () => new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = dataSource,
            Password = password,
            AllowUnencryptedAtRest = password is null,
        });

        open.Should().Throw<StoreOpenException>().Which.Failure.Should().Be(StoreOpenFailure.NetworkFilesystem);
    }

    [SkippableTheory]
    [SupportedOSPlatform("windows")]
    [InlineData("device-path-pw")]
    [InlineData(null)]
    public void A_store_at_a_verbatim_path_that_sqlite_would_open_as_another_file_is_refused(string? password)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), WindowsOnly);

        // Through \\?\ a folder can be named "folder.", which the ordinary spelling normalises to "folder", another folder.
        // SQLite normalises a verbatim path the same way on either file layer, so it would append to the neighbour's
        // database. The factory refuses the path before anything is opened, and names the file SQLite would have opened.
        var root = Directory.CreateTempSubdirectory("metatron-verbatim-");
        var dottedFolder = @"\\?\" + Path.Combine(root.FullName, "folder.");
        try
        {
            var neighbour = Path.Combine(root.FullName, "folder", "events.db");
            Directory.CreateDirectory(Path.GetDirectoryName(neighbour)!);
            File.WriteAllText(neighbour, "the database in the neighbouring folder");
            Directory.CreateDirectory(dottedFolder);

            var open = () => new SqliteConnectionFactory(new SqliteDatabaseOptions
            {
                DataSource = Path.Combine(dottedFolder, "events.db"),
                Password = password,
                AllowUnencryptedAtRest = password is null,
            });

            open.Should().Throw<ArgumentException>().Which.Message.Should().Contain("different file").And.Contain(neighbour);
            File.ReadAllText(neighbour).Should().Be("the database in the neighbouring folder", "nothing may be written to it");
            Directory.EnumerateFileSystemEntries(dottedFolder).Should().BeEmpty("nothing is created at the refused path");
        }
        finally
        {
            // Only the verbatim spelling reaches "folder.", so it is removed by that spelling before its parent.
            if (Directory.Exists(dottedFolder))
                Directory.Delete(dottedFolder, recursive: true);
            root.Delete(recursive: true);
        }
    }
}
