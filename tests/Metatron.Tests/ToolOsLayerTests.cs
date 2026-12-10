using System.Runtime.Versioning;
using Metatron.Tests.Fakes;
using Metatron.Tool;
using Microsoft.Data.Sqlite;
using static Metatron.Tests.Fakes.InspectorCli;

namespace Metatron.Tests;

/// <summary>
/// The inspector opens a database without a key through SQLite's own operating-system layer (its VFS: "win32" or
/// "unix"), never through the layer SQLite3MultipleCiphers puts in front of it, which drops the error of a failed read
/// and lets SQLite judge a page it never read. The data source that does this is a SQLite filename URI, so every path
/// shape the tool accepts must still open, and read, the file it names.
/// </summary>
public sealed class ToolOsLayerTests
{
    private const string Fixture = "legacy-unkeyed-66.db";

    // What `stats` prints once it has read every event of the fixture.
    private const string AllEventsRead = "events         : 66";

    // SQLITE_IOERR (https://sqlite.org/rescode.html): the operating system reported an I/O error. SQLite's own Windows
    // layer returns SQLITE_IOERR_READ, whose primary code this is, for a read the system refused.
    private const int SqliteIoError = 10;

    // SQLite's own VFS on this operating system, the default each registers (https://sqlite.org/vfs.html).
    private static string OwnVfs => OperatingSystem.IsWindows() ? "win32" : "unix";

    [SkippableFact]
    [Trait("Platform", "Windows")]
    [SupportedOSPlatform("windows")] // Tells the platform analyzer the lock calls below are reached only on Windows (it skips elsewhere).
    public void A_read_another_process_refuses_reaches_sqlite_as_an_io_error_never_as_a_page()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows byte-range locks are mandatory; POSIX record locks are advisory and do not block a read.");

        // Page 1 (the file header and the schema) stays readable, so the open succeeds; every page of the events table
        // is locked by another handle. SQLite3MultipleCiphers' layer would hand SQLite the unfilled page buffer as if
        // the read had succeeded, and SQLite would report a corrupt page or return rows the file does not hold. SQLite's
        // own layer reports the refused read. This is the behaviour the inspector's routing exists for; the tool's
        // after-the-fact readability check would turn either answer into "locked", so it is tested here, below the CLI.
        using var db = CopyOfLegacyFixture(Fixture);
        var firstPage = PageSize(db.DbFile);
        using var holder = new FileStream(db.DbFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        var lockedBytes = holder.Length - firstPage;
        lockedBytes.Should().BePositive("the fixture must have pages after the first for the lock to cover");
        holder.Lock(firstPage, lockedBytes);
        try
        {
            using var connection = DatabaseOpener.Open(db.DbFile, password: null);
            var rows = 0;
            var readEveryEvent = () =>
            {
                using var select = connection.CreateCommand();
                select.CommandText = "SELECT sequence, payload FROM events;";
                using var reader = select.ExecuteReader();
                while (reader.Read())
                    rows++;
            };

            readEveryEvent.Should().Throw<SqliteException>("the operating system refused the read")
                .Which.SqliteErrorCode.Should().Be(SqliteIoError, "a refused read is an I/O error, not a damaged page");
            rows.Should().Be(0, "no row can come from a page nobody read");
        }
        finally
        {
            holder.Unlock(firstPage, lockedBytes);
        }
    }

    [Fact]
    [Trait("Platform", "Windows")] // Expects "win32" on Windows and "unix" elsewhere: each machine checks its own arm.
    public void A_database_opened_without_a_key_runs_on_sqlites_own_layer_and_a_keyed_one_on_the_cipher_layer()
    {
        using var plain = CopyOfLegacyFixture(Fixture);
        using (var connection = DatabaseOpener.Open(plain.DbFile, password: null))
            SqliteVfsName.Of(connection).Should().Be(OwnVfs, "nothing sits between SQLite and the operating system for a keyless open");

        // The keyed open shows the probe tells the layers apart: decryption needs SQLite3MultipleCiphers' layer.
        using var keyed = new TempDbPath();
        SeedStore(keyed.DbFile, 1, "a-key");
        using (var connection = DatabaseOpener.Open(keyed.DbFile, "a-key"))
            SqliteVfsName.Of(connection).Should().Contain("multipleciphers").And.EndWith("/" + OwnVfs);
    }

    [Theory]
    [Trait("Platform", "Windows")] // The layer the open uses is "win32" on Windows and "unix" elsewhere.
    [InlineData("with space")]
    [InlineData("%41")] // A URI decodes "%41" to "A": the folder must be found by its literal name.
    [InlineData("hash#mark")] // "#" starts a URI fragment.
    [InlineData("amp&eq=ual")] // "&" and "=" separate query parameters, which the path is not.
    [InlineData("Ünïcødé データ")]
    [InlineData("c1\u0085control")] // A C1 control character is escaped as its two UTF-8 bytes, which SQLite decodes back.
    public void A_database_in_a_folder_with_uri_significant_characters_opens_and_reads(string folder)
    {
        var root = Directory.CreateTempSubdirectory("metatron-path-");
        try
        {
            var dbFile = CopyFixtureInto(Path.Combine(root.FullName, folder));

            ShouldOpenOnTheOwnLayerAndRead(dbFile);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [SkippableTheory]
    [InlineData("question?mark")] // "?" starts a URI's query.
    [InlineData(@"back\slash")] // A separator on Windows, an ordinary character of a name elsewhere.
    public void A_database_in_a_folder_whose_name_windows_forbids_opens_and_reads(string folder)
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows forbids '?' in a file name and reads '\\' as a separator.");

        var root = Directory.CreateTempSubdirectory("metatron-path-");
        try
        {
            var dbFile = CopyFixtureInto(Path.Combine(root.FullName, folder));

            ShouldOpenOnTheOwnLayerAndRead(dbFile);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    [Trait("Platform", "Windows")] // The layer the open uses is "win32" on Windows and "unix" elsewhere.
    public void A_database_named_by_a_relative_path_opens_and_reads()
    {
        var relativeFolder = $"metatron-relative-{Guid.NewGuid():N}";
        try
        {
            CopyFixtureInto(Path.Combine(Environment.CurrentDirectory, relativeFolder));

            ShouldOpenOnTheOwnLayerAndRead(Path.Combine(relativeFolder, "events.db"));
        }
        finally
        {
            Directory.Delete(Path.Combine(Environment.CurrentDirectory, relativeFolder), recursive: true);
        }
    }

    private const string DriveRelative = "a drive-relative path (D:folder\\file)";
    private const string Unc = "a UNC path (\\\\localhost\\C$\\...)";
    private const string Verbatim = "a verbatim drive path (\\\\?\\C:\\...)";
    private const string VerbatimUnc = "a verbatim UNC path (\\\\?\\UNC\\localhost\\C$\\...)";

    [SkippableTheory]
    [Trait("Platform", "Windows")]
    [InlineData(DriveRelative)]
    [InlineData(Unc)]
    [InlineData(Verbatim)]
    [InlineData(VerbatimUnc)]
    public void A_database_named_by_a_windows_path_form_opens_and_reads_on_sqlites_own_layer(string form)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "These path forms exist only on Windows.");

        var relativeFolder = $"metatron-form-{Guid.NewGuid():N}";
        var folder = Path.Combine(Environment.CurrentDirectory, relativeFolder);
        try
        {
            var dbFile = CopyFixtureInto(folder);
            var path = form switch
            {
                // The drive letter without a root resolves against the current folder on that drive.
                DriveRelative => $"{dbFile[0]}:{Path.Combine(relativeFolder, "events.db")}",
                Unc => AdministrativeShare(dbFile),
                Verbatim => @"\\?\" + dbFile,
                _ => @"\\?\UNC\" + AdministrativeShare(dbFile)[2..],
            };

            ShouldOpenOnTheOwnLayerAndRead(path);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [SkippableFact]
    [Trait("Platform", "Windows")]
    public void A_database_named_by_a_device_path_still_opens_and_reads()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Device paths exist only on Windows.");

        // A device path names the device namespace and has no file: URI spelling, so SQLite receives it unchanged, on
        // the default layer; it must still open.
        var root = Directory.CreateTempSubdirectory("metatron-path-");
        try
        {
            var path = @"\\.\" + CopyFixtureInto(root.FullName);

            var (exit, stdout, stderr) = Run("stats", path);

            exit.Should().Be(ExitCode.Ok, "{0}: stderr was: {1}", path, stderr);
            stdout.Should().Contain(AllEventsRead);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [SkippableFact]
    [Trait("Platform", "Windows")]
    public void A_verbatim_path_is_never_opened_as_the_other_file_its_plain_spelling_names()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Verbatim paths exist only on Windows.");

        // Through \\?\ a folder can be named "folder.", which the ordinary spelling normalises to "folder", another
        // folder. SQLite normalises a verbatim path the same way on either layer and would read the neighbour's
        // database, so the inspector refuses the path and names the file SQLite would have opened.
        var root = Directory.CreateTempSubdirectory("metatron-path-");
        var dottedFolder = @"\\?\" + Path.Combine(root.FullName, "folder.");
        try
        {
            CopyFixtureInto(Path.Combine(root.FullName, "folder"));
            Directory.CreateDirectory(dottedFolder);
            var named = Path.Combine(dottedFolder, "events.db");
            File.WriteAllText(named, "not the database in the neighbouring folder");

            var (exit, stdout, stderr) = Run("stats", named);

            exit.Should().Be(ExitCode.Failure, "{0}: stdout was: {1}; stderr was: {2}", named, stdout, stderr);
            stdout.Should().BeEmpty("no row of folder\\events.db, a file the path does not name, may be printed");
            stderr.Should().Contain("different file").And.Contain(Path.Combine(root.FullName, "folder", "events.db"));
            ShouldShowNoStackTrace(stderr);
        }
        finally
        {
            // Only the verbatim spelling reaches "folder.", so it is removed by that spelling before its parent.
            if (Directory.Exists(dottedFolder))
                Directory.Delete(dottedFolder, recursive: true);
            root.Delete(recursive: true);
        }
    }

    // Runs `stats` on the path and opens it the way every verb does: the verb must read every event, and the open must
    // run on SQLite's own layer.
    private static void ShouldOpenOnTheOwnLayerAndRead(string path)
    {
        var (exit, stdout, stderr) = Run("stats", path);
        exit.Should().Be(ExitCode.Ok, "{0}: stderr was: {1}", path, stderr);
        stdout.Should().Contain(AllEventsRead);

        using var connection = DatabaseOpener.Open(path, password: null);
        SqliteVfsName.Of(connection).Should().Be(OwnVfs, "{0} must open without SQLite3MultipleCiphers' layer", path);
    }

    // Copies the fixture to `folder`/events.db, creating the folder, and returns the file's path.
    private static string CopyFixtureInto(string folder)
    {
        Directory.CreateDirectory(folder);
        using var fixture = CopyOfLegacyFixture(Fixture);
        var dbFile = Path.Combine(folder, "events.db");
        File.Copy(fixture.DbFile, dbFile);
        return dbFile;
    }

    // `dbFile` (C:\...) through the machine's administrative share for its drive (\\localhost\C$\...); the test is
    // skipped when the share cannot be reached (administrative shares turned off, or no right to use them).
    private static string AdministrativeShare(string dbFile)
    {
        var unc = $@"\\localhost\{dbFile[0]}${dbFile[2..]}";
        Skip.IfNot(File.Exists(unc), $"the administrative share for drive {dbFile[0]} (\\\\localhost\\{dbFile[0]}$) cannot be reached here.");
        return unc;
    }

    // The database's page size: the big-endian 16-bit value at offset 16 of the file header, where 1 stands for 65536.
    private static int PageSize(string dbFile)
    {
        Span<byte> header = stackalloc byte[18];
        using (var fs = new FileStream(dbFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            fs.ReadExactly(header);
        var stored = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(header[16..]);
        return stored == 1 ? 65536 : stored;
    }
}
