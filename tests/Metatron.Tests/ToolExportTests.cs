using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Metatron.Sqlite;
using Metatron.Tests.Fakes;
using Metatron.Tool;
using Metatron.Trace;
using static Metatron.Tests.Fakes.InspectorCli;

namespace Metatron.Tests;

/// <summary>
/// The `metatron export` verb (ADR-0016) is read-only by contract: it must never write over the database it
/// is inspecting, whatever path <c>--output</c> names, and it replaces an output file only with a complete export.
/// Driven in-process through the CLI entry point.
/// </summary>
public sealed partial class ToolExportTests
{
    // The plaintext stores these tests export hold this many events, so export needs no plaintext acknowledgement.
    private const int SeededEvents = 3;

    private const string CannotCreateSymbolicLink =
        "Windows lets only an administrator, or a user in Developer Mode, create a symbolic link; every other platform runs this.";

    [Fact]
    public void Export_refuses_an_output_path_that_is_the_database()
    {
        using var path = new TempDbPath();
        SeedStore(path.DbFile, SeededEvents);

        var before = File.ReadAllBytes(path.DbFile);

        var (exit, _, stderr) = Run("export", path.DbFile, "--output", path.DbFile);

        File.ReadAllBytes(path.DbFile).Should().Equal(before, "export must never write over the database it reads");
        exit.Should().Be(ExitCode.UsageError, "an export onto its own source database is a mistake in the command line");
        stderr.Should().Contain(path.DbFile + ".partial",
            "an existing regular file is replaced through FILE.partial, so the refusal names both files the export would write");
    }

    [Theory]
    [InlineData("-wal")]
    [InlineData("-shm")]
    [InlineData("-journal")]
    public void Export_refuses_an_output_path_that_is_a_sidecar_of_the_database(string suffix)
    {
        // SQLite keeps its write-ahead log, the log's shared-memory index and the rollback journal beside the database,
        // under the database's name plus a suffix. Writing NDJSON over any of them damages the database: a journal, for
        // one, is rolled back into it on the next open.
        using var path = new TempDbPath();
        SeedStore(path.DbFile, SeededEvents);
        var sidecar = path.DbFile + suffix;
        var before = File.ReadAllBytes(path.DbFile);

        var (exit, stdout, stderr) = Run("export", path.DbFile, "--output", sidecar);

        exit.Should().Be(ExitCode.UsageError, "'{0}' is a sidecar of the database; stderr was: {1}", sidecar, stderr);
        stderr.Should().Contain(sidecar).And.Contain("sidecar");
        stdout.Should().NotContain("Exported");
        File.ReadAllBytes(path.DbFile).Should().Equal(before, "export must never write over the database it reads");
    }

    [SkippableFact]
    [Trait("Platform", "Windows")]
    public void Export_refuses_a_spelling_of_the_database_that_differs_only_in_case()
    {
        // The Windows and macOS file systems ignore case by default, so there a path that differs from the database's
        // only in case names the database, or one of its sidecars. The journal of a WAL database does not exist, so for
        // it only a case-blind comparison of the spelling can see that the output is the journal.
        Skip.If(OperatingSystem.IsLinux(), "Linux file systems are case-sensitive; there a case variant names a different file.");

        using var path = new TempDbPath();
        SeedStore(path.DbFile, SeededEvents);
        var upperCaseName = Path.Combine(Path.GetDirectoryName(path.DbFile)!, Path.GetFileName(path.DbFile).ToUpperInvariant());
        upperCaseName.Should().NotBe(path.DbFile, "the test needs a spelling that differs in case");
        var before = File.ReadAllBytes(path.DbFile);

        foreach (var output in new[] { upperCaseName, upperCaseName + "-JOURNAL" })
        {
            var (exit, _, stderr) = Run("export", path.DbFile, "--output", output);

            exit.Should().Be(ExitCode.UsageError, "'{0}' names the database or its journal; stderr was: {1}", output, stderr);
        }

        File.ReadAllBytes(path.DbFile).Should().Equal(before, "export must never write over the database it reads");
        File.Exists(path.DbFile + "-journal").Should().BeFalse("export must not create a journal beside the database");
    }

    [SkippableFact]
    public void Export_refuses_a_symbolic_link_to_the_database()
    {
        // An export writes through a symbolic link, so an export to a link to the database would replace the database.
        using var path = new TempDbPath();
        SeedStore(path.DbFile, SeededEvents);
        var link = path.DbFile + ".symlink";
        Skip.IfNot(TryCreateSymbolicLink(link, path.DbFile), CannotCreateSymbolicLink);
        try
        {
            var before = File.ReadAllBytes(path.DbFile);

            var (exit, _, stderr) = Run("export", path.DbFile, "--output", link);

            exit.Should().Be(ExitCode.UsageError, "the link names the database; stderr was: {0}", stderr);
            stderr.Should().Contain(link).And.NotContain(".partial",
                "a link is written in place, never staged, so the refusal names no partial file the export would not write");
            File.ReadAllBytes(path.DbFile).Should().Equal(before, "export must never write over the database it reads, through any link");
        }
        finally
        {
            File.Delete(link);
        }
    }

    [Fact]
    public void Export_refuses_a_hard_link_to_the_database()
    {
        // A hard link is a second name for the same file: no spelling of it resembles the database's path, so only
        // the file's identity can tell that writing there destroys the database.
        using var path = new TempDbPath();
        SeedStore(path.DbFile, SeededEvents);
        var link = path.DbFile + ".hardlink";
        CreateHardLink(link, path.DbFile);
        try
        {
            var before = File.ReadAllBytes(path.DbFile);

            var (exit, _, stderr) = Run("export", path.DbFile, "--output", link);

            File.ReadAllBytes(path.DbFile).Should().Equal(before, "export must never write over the database it reads, under any name");
            exit.Should().Be(ExitCode.UsageError, "a second name for the database is still the database; stderr was: {0}", stderr);
            stderr.Should().Contain(link);
        }
        finally
        {
            File.Delete(link);
        }
    }

    [SkippableFact]
    [Trait("Platform", "Windows")]
    public void Export_refuses_a_verbatim_path_to_the_database()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), @"The \\?\ prefix exists only on Windows.");

        using var path = new TempDbPath();
        SeedStore(path.DbFile, SeededEvents);
        var verbatim = @"\\?\" + Path.GetFullPath(path.DbFile);
        var before = File.ReadAllBytes(path.DbFile);

        var (exit, _, stderr) = Run("export", path.DbFile, "--output", verbatim);

        File.ReadAllBytes(path.DbFile).Should().Equal(before, "a verbatim spelling of the database's path still names the database");
        exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
    }

    [Fact]
    [Trait("Platform", "Windows")]
    public void Export_refuses_a_sidecar_named_through_a_linked_directory()
    {
        // A WAL database has no rollback journal, so no file identity can match that sidecar; only following the link
        // in the folder part of the path shows that the output lands beside the database, where a file of NDJSON
        // would read as a journal to roll back. A junction on Windows, a symbolic link elsewhere.
        var folder = Path.Combine(Path.GetTempPath(), $"metatron-test-{Guid.NewGuid():N}");
        var link = folder + "-link";
        Directory.CreateDirectory(folder);
        try
        {
            var dbFile = Path.Combine(folder, "events.db");
            SeedStore(dbFile, SeededEvents);
            CreateDirectoryLink(link, folder);

            var (exit, _, stderr) = Run("export", dbFile, "--output", Path.Combine(link, "events.db-journal"));

            exit.Should().Be(ExitCode.UsageError, "the output is the database's journal under another folder name; stderr was: {0}", stderr);
            File.Exists(dbFile + "-journal").Should().BeFalse("export must not create a journal beside the database");
        }
        finally
        {
            RemoveDirectoryLink(link);
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Export_refuses_a_sidecar_named_through_a_link_whose_target_runs_through_another_link()
    {
        // The second link's target is spelled through the first link, so following the second link alone leaves a
        // spelling that still holds a link; each target must be resolved in turn. This is the shape of the macOS
        // temporary folder, /var/folders/..., where /var is itself a link to /private/var.
        var folder = Path.Combine(Path.GetTempPath(), $"metatron-test-{Guid.NewGuid():N}");
        var first = folder + "-first";
        var second = folder + "-second";
        Directory.CreateDirectory(Path.Combine(folder, "store"));
        try
        {
            var dbFile = Path.Combine(folder, "store", "events.db");
            SeedStore(dbFile, SeededEvents);
            CreateDirectoryLink(first, folder);
            CreateDirectoryLink(second, Path.Combine(first, "store"));

            var (exit, _, stderr) = Run("export", dbFile, "--output", Path.Combine(second, "events.db-journal"));

            exit.Should().Be(ExitCode.UsageError, "the output is the database's journal through two links; stderr was: {0}", stderr);
            File.Exists(dbFile + "-journal").Should().BeFalse("export must not create a journal beside the database");
        }
        finally
        {
            RemoveDirectoryLink(second);
            RemoveDirectoryLink(first);
            Directory.Delete(folder, recursive: true);
        }
    }

    [SkippableFact]
    public void Export_refuses_a_sidecar_named_through_a_link_whose_target_climbs_out_of_another_link()
    {
        // POSIX applies ".." in a link's target to the folder reached so far, after the link before it is followed
        // (path_resolution(7)): with `into-sub` -> store/sub, the target `into-sub/..` is the store folder, not the
        // folder that holds `into-sub`.
        Skip.If(OperatingSystem.IsWindows(), "This checks the POSIX rule for '..' in a symbolic link's target.");

        var folder = Path.Combine(Path.GetTempPath(), $"metatron-test-{Guid.NewGuid():N}");
        var store = Path.Combine(folder, "store");
        var links = Path.Combine(folder, "links");
        Directory.CreateDirectory(Path.Combine(store, "sub"));
        Directory.CreateDirectory(links);
        try
        {
            var dbFile = Path.Combine(store, "events.db");
            SeedStore(dbFile, SeededEvents);
            Directory.CreateSymbolicLink(Path.Combine(links, "into-sub"), Path.Combine(store, "sub"));
            var climbing = Path.Combine(links, "climbing");
            Directory.CreateSymbolicLink(climbing, "into-sub/..");

            var (exit, _, stderr) = Run("export", dbFile, "--output", Path.Combine(climbing, "events.db-journal"));

            exit.Should().Be(ExitCode.UsageError, "the output is the database's journal; stderr was: {0}", stderr);
            File.Exists(dbFile + "-journal").Should().BeFalse("export must not create a journal beside the database");
        }
        finally
        {
            Directory.Delete(folder, recursive: true); // Removes the links themselves; it never follows them.
        }
    }

    [SkippableFact]
    public void Export_through_a_link_loop_ends_with_an_error_and_writes_nothing()
    {
        // A link that names itself can never be followed to an end. The output check must give up on it, not walk it
        // forever, and the export then fails as the operating system refuses the path.
        using var path = new TempDbPath();
        SeedStore(path.DbFile, SeededEvents);
        var folder = Path.Combine(Path.GetTempPath(), $"metatron-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var loop = Path.Combine(folder, "loop");
            Skip.IfNot(TryCreateSymbolicLink(loop, loop), CannotCreateSymbolicLink);

            var (exit, _, stderr) = Run("export", path.DbFile, "--output", Path.Combine(loop, "events.ndjson"));

            exit.Should().NotBe(ExitCode.Ok, "no file can be written under a link loop; stderr was: {0}", stderr);
            ShouldShowNoStackTrace(stderr);
            Directory.EnumerateFileSystemEntries(folder).Should().Equal([loop], "a failed export leaves nothing behind");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [SkippableFact]
    [Trait("Platform", "Windows")]
    [SupportedOSPlatform("windows")] // skips first elsewhere, so the Windows-only calls are never reached there
    public void Export_refuses_a_sidecar_named_through_a_junction_to_a_volume_guid_path()
    {
        // A junction to \\?\Volume{...}\ is how a volume is mounted in a folder (Disk Management makes the same reparse
        // point), and making one needs no privilege. .NET reports its target as "Volume{...}\", with no prefix, and 0.50.1's
        // own walk read that as a relative path and missed the sidecar: MEASURED, the export exited 0 and wrote NDJSON as
        // the journal. The junction here goes to the volume that holds the temporary folder, so no second volume is needed,
        // and it names the test's own store folder on that volume, never the volume's root: a junction left behind by a
        // killed test host then reaches only this folder, so no later recursive delete can walk through it into the drive.
        Skip.IfNot(OperatingSystem.IsWindows(), "A volume GUID path and a junction exist only on Windows.");

        var folder = Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"metatron-test-{Guid.NewGuid():N}"));
        var store = Path.Combine(folder, "store");
        var links = Path.Combine(folder, "links");
        Directory.CreateDirectory(store);
        Directory.CreateDirectory(links);
        try
        {
            var volume = VolumeGuidPathOf(folder);
            Skip.If(volume is null, $"The temporary folder '{folder}' is not on a local volume with a volume GUID path (a network drive has none).");
            var dbFile = Path.Combine(store, "events.db");
            SeedStore(dbFile, SeededEvents);
            var mounted = Path.Combine(links, "mounted");
            // The store folder spelled through its volume GUID path: \\?\Volume{...}\<path below the drive root>\store\.
            var root = Path.GetPathRoot(store)!;
            CreateDirectoryLink(mounted, volume! + store[root.Length..] + Path.DirectorySeparatorChar);
            var output = Path.Combine(mounted, "events.db-journal");
            File.Exists(Path.Combine(mounted, "events.db")).Should().BeTrue("the junction reaches the database's own folder");

            var (exit, _, stderr) = Run("export", dbFile, "--output", output);

            exit.Should().Be(ExitCode.UsageError, "the output is the database's journal through a mounted folder; stderr was: {0}", stderr);
            File.Exists(dbFile + "-journal").Should().BeFalse("export must not create a journal beside the database");
        }
        finally
        {
            RemoveDirectoryLink(Path.Combine(links, "mounted"));
            Directory.Delete(folder, recursive: true);
        }
    }

    [SkippableFact]
    [Trait("Platform", "Windows")]
    [SupportedOSPlatform("windows")] // skips first elsewhere, so the Windows-only calls are never reached there
    public void Export_refuses_a_dangling_link_to_a_sidecar_spelled_with_a_volume_guid_path()
    {
        // A write through a link whose target does not exist creates the target, so the target is where the export would
        // land. .NET reports this link's target as "\?\Volume{...}\...", with one backslash missing (MEASURED, .NET 10), so
        // the check reads the reparse point itself.
        Skip.IfNot(OperatingSystem.IsWindows(), "A volume GUID path exists only on Windows.");

        var folder = Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"metatron-test-{Guid.NewGuid():N}"));
        Directory.CreateDirectory(folder);
        try
        {
            var volume = VolumeGuidPathOf(folder);
            Skip.If(volume is null, $"The temporary folder '{folder}' is not on a local volume with a volume GUID path (a network drive has none).");
            var dbFile = Path.Combine(folder, "events.db");
            SeedStore(dbFile, SeededEvents);
            var journal = dbFile + "-journal";
            var link = Path.Combine(folder, "out.ndjson");
            Skip.IfNot(TryCreateSymbolicLink(link, volume + journal[Path.GetPathRoot(journal)!.Length..]), CannotCreateSymbolicLink);

            var (exit, _, stderr) = Run("export", dbFile, "--output", link);

            exit.Should().Be(ExitCode.UsageError, "the link's target is the database's journal; stderr was: {0}", stderr);
            File.Exists(journal).Should().BeFalse("export must not create a journal beside the database");
        }
        finally
        {
            Directory.Delete(folder, recursive: true); // Removes the link itself; it never follows it.
        }
    }

    [SkippableFact]
    public void Export_refuses_a_dangling_link_to_a_sidecar()
    {
        // The link's target does not exist, so no system call resolves it, and a write through it creates the journal.
        using var path = new TempDbPath();
        SeedStore(path.DbFile, SeededEvents);
        var journal = path.DbFile + "-journal";
        var link = path.DbFile + ".out";
        Skip.IfNot(TryCreateSymbolicLink(link, journal), CannotCreateSymbolicLink);
        try
        {
            var (exit, _, stderr) = Run("export", path.DbFile, "--output", link);

            exit.Should().Be(ExitCode.UsageError, "the link's target is the database's journal; stderr was: {0}", stderr);
            File.Exists(journal).Should().BeFalse("export must not create a journal beside the database");
        }
        finally
        {
            File.Delete(link);
        }
    }

    [SkippableFact]
    [Trait("Platform", "Windows")]
    public void Export_refuses_a_sidecar_beside_a_database_path_that_is_a_symbolic_link_on_windows()
    {
        // SQLite on Windows keeps the sidecars beside the path it was given, even when that path is a link, so the
        // journal of links\link.db is links\link.db-journal, which no spelling of the real database's path names.
        Skip.IfNot(OperatingSystem.IsWindows(), "SQLite keeps the sidecars beside a linked database path only on Windows.");

        ExportRefusesBothSetsOfSidecarsForALinkedDatabase(sqliteKeepsSidecarsBesideTheLink: true);
    }

    [SkippableFact]
    public void Export_refuses_a_sidecar_beside_a_database_path_that_is_a_symbolic_link_on_linux_and_macos()
    {
        // SQLite on Linux and macOS follows the link and keeps the sidecars beside the real file. The name beside the link
        // is refused too, on every system: it is where Windows would put the sidecar, and refusing it costs nothing.
        Skip.If(OperatingSystem.IsWindows(), "The Windows placement is covered by its own test.");

        ExportRefusesBothSetsOfSidecarsForALinkedDatabase(sqliteKeepsSidecarsBesideTheLink: false);
    }

    // With links/link.db a symbolic link to real/events.db, export through the link refuses both links/link.db-journal
    // and real/events.db-journal. First it checks where SQLite actually keeps this system's sidecars, so the test says
    // so when SQLite changes its placement.
    private static void ExportRefusesBothSetsOfSidecarsForALinkedDatabase(bool sqliteKeepsSidecarsBesideTheLink)
    {
        var folder = Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"metatron-test-{Guid.NewGuid():N}"));
        var real = Path.Combine(folder, "real");
        var links = Path.Combine(folder, "links");
        Directory.CreateDirectory(real);
        Directory.CreateDirectory(links);
        try
        {
            var dbFile = Path.Combine(real, "events.db");
            SeedStore(dbFile, SeededEvents);
            var link = Path.Combine(links, "link.db");
            Skip.IfNot(TryCreateSymbolicLink(link, dbFile), CannotCreateSymbolicLink);

            using (var connection = PlaintextFactory(link).Open())
            {
                using var read = connection.CreateCommand();
                read.CommandText = "SELECT count(*) FROM events;";
                read.ExecuteScalar();
                File.Exists(link + "-shm").Should().Be(sqliteKeepsSidecarsBesideTheLink, "the WAL index is beside the link only on Windows");
                File.Exists(dbFile + "-shm").Should().Be(!sqliteKeepsSidecarsBesideTheLink, "the WAL index is beside the real file elsewhere");
            }

            foreach (var output in new[] { link + "-journal", dbFile + "-journal" })
            {
                var (exit, _, stderr) = Run("export", link, "--output", output);

                exit.Should().Be(ExitCode.UsageError, "'{0}' is where SQLite keeps a sidecar of the linked database; stderr was: {1}", output, stderr);
                File.Exists(output).Should().BeFalse("export must not create a sidecar of the database");
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true); // Removes the link itself; it never follows it.
        }
    }

    [SkippableFact]
    [Trait("Platform", "Windows")]
    public void Export_refuses_a_sidecar_spelled_with_a_device_prefix()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), @"The \\?\ and \\.\ prefixes exist only on Windows.");

        using var path = new TempDbPath();
        SeedStore(path.DbFile, SeededEvents);
        var full = Path.GetFullPath(path.DbFile);

        // The journal: a WAL database has none, so only the spelling can show these name one of its sidecars.
        foreach (var output in new[] { @"\\?\" + full + "-journal", @"\\.\" + full + "-journal" })
        {
            var (exit, _, stderr) = Run("export", path.DbFile, "--output", output);

            exit.Should().Be(ExitCode.UsageError, "'{0}' names a sidecar of the database; stderr was: {1}", output, stderr);
            File.Exists(path.DbFile + "-journal").Should().BeFalse("export must not create a journal beside the database");
        }
    }

    [Fact]
    public void Export_refuses_an_output_whose_partial_file_would_be_the_database()
    {
        // The export writes FILE.partial first, so an --output of FILE is refused when FILE.partial is the database.
        var dbFile = Path.Combine(Path.GetTempPath(), $"metatron-test-{Guid.NewGuid():N}.ndjson.partial");
        try
        {
            SeedStore(dbFile, SeededEvents);
            var before = File.ReadAllBytes(dbFile);

            var (exit, _, stderr) = Run("export", dbFile, "--output", dbFile[..^".partial".Length]);

            exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
            File.ReadAllBytes(dbFile).Should().Equal(before, "export must never write over the database it reads");
        }
        finally
        {
            foreach (var file in new[] { dbFile, dbFile + "-wal", dbFile + "-shm" })
                File.Delete(file);
        }
    }

    [Fact]
    public void Export_to_a_directory_is_a_usage_error_that_says_so()
    {
        using var path = new TempDbPath();
        SeedStore(path.DbFile, SeededEvents);

        var (exit, _, stderr) = Run("export", path.DbFile, "--output", Path.GetTempPath());

        exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
        stderr.Should().Contain("is a directory");
    }

    [SkippableFact]
    [Trait("Platform", "Windows")]
    public void Export_refuses_a_read_only_output_before_reading_anything()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The read-only attribute is a Windows notion; on POSIX, permissions do not bind a root test host.");

        using var path = new TempDbPath();
        SeedStore(path.DbFile, SeededEvents);
        var output = path.DbFile + ".ndjson";
        File.WriteAllText(output, "previous export\n");
        File.SetAttributes(output, FileAttributes.ReadOnly);
        try
        {
            var (exit, _, stderr) = Run("export", path.DbFile, "--output", output);

            exit.Should().Be(ExitCode.Failure, "stderr was: {0}", stderr);
            stderr.Should().Contain("permission denied");
            File.ReadAllText(output).Should().Be("previous export\n");
            File.Exists(output + ".partial").Should().BeFalse();
        }
        finally
        {
            File.SetAttributes(output, FileAttributes.Normal);
            File.Delete(output);
        }
    }

    [Fact]
    public void A_failed_export_leaves_an_existing_output_file_as_it_was()
    {
        using var db = CopyOfLegacyFixture("legacy-unkeyed-66.db");
        // One above the last payload codec marker a Metatron writer stores: row 60 cannot be decoded.
        SqliteRaw.Exec(PlaintextFactory(db.DbFile), $"UPDATE events SET payload_codec = {PayloadCodecMarker.EncryptedCompressedLabelled + 1} WHERE sequence = 60;");
        var output = db.DbFile + ".ndjson";
        File.WriteAllText(output, "previous export\n");
        try
        {
            var (exit, _, stderr) = Run("export", db.DbFile, "--output", output);

            exit.Should().Be(ExitCode.Corrupt, "row 60 cannot be exported; stderr was: {0}", stderr);
            File.ReadAllText(output).Should().Be("previous export\n", "the export replaces the file only once every event is written");
            File.Exists(output + ".partial").Should().BeFalse();

            // The same export of an undamaged log replaces the file whole.
            SqliteRaw.Exec(PlaintextFactory(db.DbFile), "UPDATE events SET payload_codec = 0 WHERE sequence = 60;");
            (exit, var stdout, stderr) = Run("export", db.DbFile, "--output", output);
            exit.Should().Be(ExitCode.Ok, "stderr was: {0}", stderr);
            stdout.Should().Contain("Exported 66 event(s)");
            NdjsonEventFormat.ReadAll(new StringReader(File.ReadAllText(output))).Should().HaveCount(66);
        }
        finally
        {
            File.Delete(output);
        }
    }

    [SkippableFact]
    public void Export_writes_through_a_symbolic_link_and_leaves_the_link_in_place()
    {
        using var path = new TempDbPath();
        SeedStore(path.DbFile, SeededEvents);
        var target = path.DbFile + ".target.ndjson";
        var link = path.DbFile + ".link.ndjson";
        File.WriteAllText(target, "previous export\n");
        try
        {
            Skip.IfNot(TryCreateSymbolicLink(link, target), CannotCreateSymbolicLink);

            var (exit, _, stderr) = Run("export", path.DbFile, "--output", link);

            exit.Should().Be(ExitCode.Ok, "stderr was: {0}", stderr);
            new FileInfo(link).LinkTarget.Should().NotBeNull("the export writes through a link; it must not replace the link with a file");
            NdjsonEventFormat.ReadAll(new StringReader(File.ReadAllText(target))).Should().HaveCount(SeededEvents, "the events land in the file the link points to");
            File.Exists(link + ".partial").Should().BeFalse("a link is written directly, never staged");
        }
        finally
        {
            File.Delete(link);
            File.Delete(target);
        }
    }

    [SkippableFact]
    public void Export_to_dev_null_succeeds_and_creates_nothing_beside_it()
    {
        Skip.If(OperatingSystem.IsWindows(), "/dev/null is the Unix null device; the Windows one is NUL, covered below.");

        using var path = new TempDbPath();
        SeedStore(path.DbFile, SeededEvents);

        var (exit, stdout, stderr) = Run("export", path.DbFile, "--output", "/dev/null");

        exit.Should().Be(ExitCode.Ok, "a character device is written directly; stderr was: {0}", stderr);
        stderr.Should().Contain("Exported 3 event(s)", "the summary of a direct export goes to stderr, where it cannot land in the NDJSON");
        stdout.Should().BeEmpty();
        File.Exists("/dev/null.partial").Should().BeFalse("nothing is staged beside a device");
    }

    [SkippableFact]
    [Trait("Platform", "Windows")]
    public void Export_to_the_windows_null_device_succeeds()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "NUL is a device only on Windows; elsewhere it is an ordinary file name.");

        using var path = new TempDbPath();
        SeedStore(path.DbFile, SeededEvents);

        var (exit, _, stderr) = Run("export", path.DbFile, "--output", "NUL");

        exit.Should().Be(ExitCode.Ok, "a device is written directly, never staged and renamed; stderr was: {0}", stderr);
        stderr.Should().Contain("Exported 3 event(s)");
        File.Exists("NUL.partial").Should().BeFalse("nothing is staged beside a device");
    }

    [SkippableFact]
    [UnsupportedOSPlatform("windows")] // Tells the platform analyzer the mode-bit calls below are never reached on Windows.
    public void Replacing_an_existing_file_keeps_its_unix_permissions()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix mode bits; on Windows File.Replace carries the replaced file's access control list over.");

        using var path = new TempDbPath();
        SeedStore(path.DbFile, SeededEvents);
        var output = path.DbFile + ".ndjson";
        File.WriteAllText(output, "previous export\n");
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            File.SetUnixFileMode(output, ownerOnly);

            var (exit, stdout, stderr) = Run("export", path.DbFile, "--output", output);

            exit.Should().Be(ExitCode.Ok, "stderr was: {0}", stderr);
            stdout.Should().Contain("Exported 3 event(s)");
            NdjsonEventFormat.ReadAll(new StringReader(File.ReadAllText(output))).Should().HaveCount(SeededEvents);
            File.GetUnixFileMode(output).Should().Be(ownerOnly, "an owner-only file stays owner-only after the export replaces it");
        }
        finally
        {
            File.Delete(output);
        }
    }

    // Creates `link` as a symbolic link to `target`, or returns false when this user may not create one.
    private static bool TryCreateSymbolicLink(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Makes `link` a second name for the directory `target`: a junction on Windows (no privilege needed, unlike a
    // directory symbolic link there), a symbolic link elsewhere.
    private static void CreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        var start = new ProcessStartInfo("cmd.exe") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in new[] { "/c", "mklink", "/J", link, target })
            start.ArgumentList.Add(argument);
        using var mklink = Process.Start(start) ?? throw new InvalidOperationException("could not start cmd.exe");
        var output = mklink.StandardOutput.ReadToEnd() + mklink.StandardError.ReadToEnd();
        mklink.WaitForExit();
        if (mklink.ExitCode != 0)
            throw new InvalidOperationException($"mklink /J '{link}' '{target}' exited {mklink.ExitCode}: {output}");
    }

    // Removes the link itself, never the directory it points to.
    private static void RemoveDirectoryLink(string link)
    {
        if (!Directory.Exists(link) && !File.Exists(link))
            return;
        if (OperatingSystem.IsWindows())
            Directory.Delete(link); // Non-recursive: removes the junction, not its target's contents.
        else
            File.Delete(link); // unlink(2) on the symbolic link.
    }

    // Gives an existing file a second name: CreateHardLinkW on Windows, ln(1) elsewhere.
    private static void CreateHardLink(string link, string existing)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!CreateHardLinkW(link, existing, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), $"CreateHardLinkW('{link}', '{existing}') failed");
            return;
        }

        var start = new ProcessStartInfo("ln") { RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(existing);
        start.ArgumentList.Add(link);
        using var ln = Process.Start(start) ?? throw new InvalidOperationException("could not start ln");
        var error = ln.StandardError.ReadToEnd();
        ln.WaitForExit();
        if (ln.ExitCode != 0)
            throw new InvalidOperationException($"ln '{existing}' '{link}' exited {ln.ExitCode}: {error}");
    }

    // The volume GUID path (\\?\Volume{...}\) of the volume that holds `path`; null when it has none, as a network share
    // has none. GetVolumeNameForVolumeMountPointW takes the volume's root, with its trailing backslash.
    [SupportedOSPlatform("windows")]
    private static string? VolumeGuidPathOf(string path)
    {
        var buffer = new char[64]; // A volume GUID path is 49 characters with its NUL; the API documents 50 as enough.
        return GetVolumeNameForVolumeMountPointW(Path.GetPathRoot(path)!, buffer, (uint)buffer.Length)
            ? new string(buffer, 0, Array.IndexOf(buffer, '\0'))
            : null;
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeNameForVolumeMountPointW(string volumeMountPoint, [Out] char[] volumeName, uint bufferLength);

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLinkW(string fileName, string existingFileName, IntPtr securityAttributes);
}
