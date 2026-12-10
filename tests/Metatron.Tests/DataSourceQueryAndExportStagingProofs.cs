using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Metatron.Tool;
using Metatron.Trace;
using Microsoft.Data.Sqlite;
using static Metatron.Tests.Fakes.InspectorCli;

namespace Metatron.Tests;

/// <summary>
/// A store opened through a SQLite <c>file:</c> URI shows its data source without the URI's query in the refusal
/// messages, <c>StorePath</c> values and log-sink lines these facts reach, so a query that carries a key stays out of
/// them; a plain path is shown whole. <c>metatron export</c> refuses an output whose staging name, the output plus
/// <c>.partial</c>, is already taken, and leaves what is there as it was; with the name free it writes the output, and a
/// staging name that is the database is refused by the database guard. Some facts set the working directory, so the
/// class runs in the WorkingDirectory collection.
/// </summary>
[Collection("WorkingDirectory")]
public sealed class DataSourceQueryAndExportStagingProofs
{
    // A made-up URI parameter value, which SQLite ignores; it stands for a query that a message must not repeat.
    private const string Marker = "MARKER-NOT-A-SECRET";

    // The events SeedStore writes for an export; a plaintext store this size needs no plaintext acknowledgement.
    private const int SeededEvents = 3;

    private const string CannotCreateSymbolicLink =
        "Windows lets only an administrator, or a user in Developer Mode, create a symbolic link; every other platform runs this.";

    private static readonly DateTimeOffset Origin = new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);

    // ---- export: a file already at the staging name ------------------------------------------------------------------

    [Fact]
    public void R01_export_keeps_a_users_own_file_at_the_staging_name_and_refuses()
    {
        using var dir = new TempDirectory("metatron-staging-", create: true);
        var dbFile = Path.Combine(dir.Path, "events.db");
        SeedStore(dbFile, SeededEvents);
        var output = Path.Combine(dir.Path, "report.ndjson");
        var partial = output + ".partial";
        var users = "my own notes, kept beside the report\n"u8.ToArray();
        File.WriteAllBytes(partial, users);

        var (exit, _, stderr) = Run("export", dbFile, "--output", output);

        File.Exists(partial).Should().BeTrue("the file at the staging name is the user's; stderr was: {0}", stderr);
        File.ReadAllBytes(partial).Should().Equal(users, "the export wrote nothing into the user's file");
        exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
        File.Exists(output).Should().BeFalse("a refused export creates no output");
    }

    [Fact]
    public void R02_the_staging_refusal_names_the_file_and_tells_the_user_to_keep_it_before_any_removal()
    {
        using var dir = new TempDirectory("metatron-staging-", create: true);
        var dbFile = Path.Combine(dir.Path, "events.db");
        SeedStore(dbFile, SeededEvents);
        var output = Path.Combine(dir.Path, "report.ndjson");
        File.WriteAllText(output + ".partial", "my own notes\n");

        var (exit, _, stderr) = Run("export", dbFile, "--output", output);

        exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
        stderr.Should().Contain(output + ".partial");
        // Case-blind: a token may open a sentence.
        stderr.Should().ContainEquivalentOf("already exists").And.ContainEquivalentOf("keep it")
            .And.ContainEquivalentOf("interrupted").And.ContainEquivalentOf("running");
        stderr.Should().NotContain("is the database being exported", "this refusal is not the database guard's");
        var firstKeepIt = stderr.IndexOf("keep it", StringComparison.OrdinalIgnoreCase);
        var firstRemove = stderr.IndexOf("remove", StringComparison.OrdinalIgnoreCase);
        firstKeepIt.Should().BeLessThan(firstRemove < 0 ? stderr.Length : firstRemove,
            "the file may be the user's own, so keeping it is the first advice");
    }

    [Fact]
    public void R03_export_refuses_a_staging_name_another_handle_holds_without_sharing_and_leaves_it_as_it_was()
    {
        // A FileStream with FileShare.None stands for the staging file of an export that is still running.
        using var dir = new TempDirectory("metatron-staging-", create: true);
        var dbFile = Path.Combine(dir.Path, "events.db");
        SeedStore(dbFile, SeededEvents);
        var output = Path.Combine(dir.Path, "report.ndjson");
        var partial = output + ".partial";
        var running = "{\"seq\":1}\n"u8.ToArray();
        File.WriteAllBytes(partial, running);

        int exit;
        string stderr;
        using (new FileStream(partial, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            (exit, _, stderr) = Run("export", dbFile, "--output", output);

        File.Exists(partial).Should().BeTrue("the held file belongs to the other export; stderr was: {0}", stderr);
        File.ReadAllBytes(partial).Should().Equal(running);
        exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
        File.Exists(output).Should().BeFalse("a refused export creates no output");
    }

    [SkippableFact]
    [Trait("Platform", "Windows")]
    public void R04_export_refuses_a_read_only_file_at_the_staging_name_and_leaves_it_as_it_was()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The read-only attribute is a Windows notion; on POSIX, permissions do not bind a root test host.");

        using var dir = new TempDirectory("metatron-staging-", create: true);
        var dbFile = Path.Combine(dir.Path, "events.db");
        SeedStore(dbFile, SeededEvents);
        var output = Path.Combine(dir.Path, "report.ndjson");
        var partial = output + ".partial";
        var users = "read-only notes\n"u8.ToArray();
        File.WriteAllBytes(partial, users);
        File.SetAttributes(partial, FileAttributes.ReadOnly);
        try
        {
            var (exit, _, stderr) = Run("export", dbFile, "--output", output);

            File.Exists(partial).Should().BeTrue("stderr was: {0}", stderr);
            File.ReadAllBytes(partial).Should().Equal(users);
            exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
            File.Exists(output).Should().BeFalse("a refused export creates no output");
        }
        finally
        {
            File.SetAttributes(partial, FileAttributes.Normal);
        }
    }

    [SkippableFact]
    public void R05_export_refuses_a_symbolic_link_at_the_staging_name_and_leaves_the_link_and_its_target_as_they_were()
    {
        using var dir = new TempDirectory("metatron-staging-", create: true);
        var dbFile = Path.Combine(dir.Path, "events.db");
        SeedStore(dbFile, SeededEvents);
        var output = Path.Combine(dir.Path, "report.ndjson");
        var partial = output + ".partial";
        var target = Path.Combine(dir.Path, "linked-notes.txt");
        var targets = "the file the link points to\n"u8.ToArray();
        File.WriteAllBytes(target, targets);
        Skip.IfNot(TryCreateSymbolicLink(partial, target), CannotCreateSymbolicLink);

        var (exit, _, stderr) = Run("export", dbFile, "--output", output);

        new FileInfo(partial).LinkTarget.Should().Be(target, "the link stays where it was; stderr was: {0}", stderr);
        File.ReadAllBytes(target).Should().Equal(targets, "nothing was written through the link");
        exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
        File.Exists(output).Should().BeFalse("a refused export creates no output");
    }

    [Fact]
    public void R06_export_with_nothing_at_the_staging_name_writes_the_output_and_leaves_no_staging_file()
    {
        using var dir = new TempDirectory("metatron-staging-", create: true);
        var dbFile = Path.Combine(dir.Path, "events.db");
        SeedStore(dbFile, SeededEvents);
        var output = Path.Combine(dir.Path, "report.ndjson");

        var (exit, _, stderr) = Run("export", dbFile, "--output", output);

        exit.Should().Be(ExitCode.Ok, "stderr was: {0}", stderr);
        NdjsonEventFormat.ReadAll(new StringReader(File.ReadAllText(output))).Should().HaveCount(SeededEvents);
        File.Exists(output + ".partial").Should().BeFalse("no staging file is left beside the output");
    }

    [Fact]
    public void R07_a_staging_name_that_is_the_database_is_refused_by_the_database_guard()
    {
        // The database is named X.partial and the output is X.
        using var dir = new TempDirectory("metatron-staging-", create: true);
        var dbFile = Path.Combine(dir.Path, "events.ndjson.partial");
        SeedStore(dbFile, SeededEvents);
        var before = File.ReadAllBytes(dbFile);

        var (exit, _, stderr) = Run("export", dbFile, "--output", Path.Combine(dir.Path, "events.ndjson"));

        exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
        stderr.Should().Contain("is the database being exported").And.NotContain("already exists",
            "the database guard answers, not the refusal of a taken staging name");
        File.ReadAllBytes(dbFile).Should().Equal(before, "the database is as it was");
    }

    // ---- a file: URI data source: the refusals of the factory --------------------------------------------------------

    [Fact]
    public void R08_the_refusal_of_a_store_with_no_key_does_not_show_the_query()
    {
        using var dir = new TempDirectory("metatron-uri-", create: true);
        var dataSource = FileUriOf(Path.Combine(dir.Path, "log.db"));

        // No Password, no RawKey and no AllowUnencryptedAtRest: the factory refuses a plaintext file.
        var open = () => new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dataSource, Pooling = false });

        ShouldNotShowTheQuery(open.Should().Throw<InvalidOperationException>().Which.Message, dataSource);
    }

    [Fact]
    public void R09_the_refusal_of_a_read_only_in_memory_store_does_not_show_the_query()
    {
        const string dataSource = "file::memory:?note=" + Marker;

        var open = () => new SqliteConnectionFactory(Options(dataSource, readOnly: true));

        ShouldNotShowTheQuery(open.Should().Throw<ArgumentException>().Which.Message, dataSource);
    }

    [Fact]
    public void R10_the_refusal_of_a_file_that_is_not_a_database_does_not_show_the_query()
    {
        using var dir = new TempDirectory("metatron-uri-", create: true);
        var dbFile = Path.Combine(dir.Path, "notes.db");
        File.WriteAllText(dbFile, string.Concat(Enumerable.Repeat("This is a text file, not a SQLite database.\n", 20)));
        var dataSource = FileUriOf(dbFile);

        var open = () => OpenStore(Options(dataSource));

        var refusal = open.Should().Throw<StoreOpenException>().Which;
        refusal.Failure.Should().Be(StoreOpenFailure.NotADatabaseOrWrongKey);
        ShouldNotShowTheQuery(refusal.Message, dataSource);
    }

    [Fact]
    public void R11_the_refusal_of_a_read_only_open_whose_uri_asks_for_more_access_does_not_show_the_query()
    {
        using var dir = new TempDirectory("metatron-uri-", create: true);
        var dbFile = Path.Combine(dir.Path, "log.db");
        WriteLog(dbFile, events: 3);
        // SQLite reads mode=rw against the read-only open flag as SQLITE_PERM.
        var dataSource = "file:" + ForwardSlashes(dbFile) + "?mode=rw&note=" + Marker;

        var open = () => OpenStore(Options(dataSource, readOnly: true));

        ShouldNotShowTheQuery(open.Should().Throw<StoreOpenException>().Which.Message, dataSource);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void R12_the_refusal_of_a_path_that_cannot_be_opened_does_not_show_the_query(bool readOnly)
    {
        // Read-only: the file is missing. Writable: its folder is missing.
        using var dir = new TempDirectory("metatron-uri-", create: true);
        var dbFile = readOnly ? Path.Combine(dir.Path, "missing.db") : Path.Combine(dir.Path, "missing-folder", "log.db");
        var dataSource = FileUriOf(dbFile);

        var open = () => OpenStore(Options(dataSource, readOnly));

        var refusal = open.Should().Throw<StoreOpenException>().Which;
        refusal.Failure.Should().Be(StoreOpenFailure.CannotOpen);
        ShouldNotShowTheQuery(refusal.Message, dataSource);
    }

    [Fact]
    public void R13_the_refusal_of_a_read_only_open_that_needs_crash_recovery_does_not_show_the_query()
    {
        // The hot rollback journal of ReadOnlyOpenTests: a copy taken while a transaction has spilled pages to the file.
        using var liveDir = new TempDirectory("metatron-uri-", create: true);
        using var copyDir = new TempDirectory("metatron-uri-", create: true);
        var liveFile = Path.Combine(liveDir.Path, "log.db");
        var copy = Path.Combine(copyDir.Path, "log.db");
        WriteLog(liveFile, events: 3, SqliteJournalMode.Delete);
        var writable = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = liveFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            JournalMode = SqliteJournalMode.Delete,
        });
        using (var writer = writable.Open())
        using (var transaction = writer.BeginTransaction())
        using (var fill = writer.CreateCommand())
        {
            // A one-page cache forces the transaction's dirty pages to the file while the journal is open.
            fill.Transaction = transaction;
            fill.CommandText = "PRAGMA cache_size=1;";
            fill.ExecuteNonQuery();

            // Spills enough rows to reach the file: a two-hundred-row insert of 4 KiB snapshots through a recursive CTE.
            fill.CommandText =
                """
                INSERT INTO snapshots (name, through_sequence, state, created_at)
                SELECT 'hot', x, randomblob(4000), 't' FROM
                    (WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 200) SELECT x FROM c);
                """;
            fill.ExecuteNonQuery();

            LockFreeCopy.Copy(liveFile, copy);
            LockFreeCopy.Copy(liveFile + "-journal", copy + "-journal");
            transaction.Rollback();
        }

        var dataSource = FileUriOf(copy);

        var open = () => OpenStore(Options(dataSource, readOnly: true));

        var refusal = open.Should().Throw<StoreOpenException>().Which;
        refusal.Failure.Should().Be(StoreOpenFailure.RecoveryRequired);
        ShouldNotShowTheQuery(refusal.Message, dataSource);
    }

    [Theory]
    [InlineData(nameof(NetworkProbeResult.Network), false, false, true)]
    [InlineData(nameof(NetworkProbeResult.Network), true, false, false)]
    [InlineData(nameof(NetworkProbeResult.Indeterminate), false, true, true)]
    [InlineData(nameof(NetworkProbeResult.Indeterminate), false, false, false)]
    public void R14_the_network_filesystem_guard_does_not_show_the_query_in_its_refusal_or_its_log_line(
        string probe, bool allowWalOnNetworkFilesystem, bool failClosedOnNetworkProbeError, bool refuses)
    {
        using var dir = new TempDirectory("metatron-uri-", create: true);
        var dataSource = FileUriOf(Path.Combine(dir.Path, "log.db"));
        var classification = Enum.Parse<NetworkProbeResult>(probe);
        var sink = new InMemoryLogSink();

        var refusal = Record.Exception(() => new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = dataSource,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            JournalMode = SqliteJournalMode.Wal,
            AllowWalOnNetworkFilesystem = allowWalOnNetworkFilesystem,
            FailClosedOnNetworkProbeError = failClosedOnNetworkProbeError,
            LogSink = sink,
            NetworkProbeForTests = _ => classification,
        }));

        if (refuses)
        {
            refusal.Should().BeOfType<StoreOpenException>().Which.Failure.Should().Be(StoreOpenFailure.NetworkFilesystem);
            ShouldNotShowTheQuery(refusal!.Message, dataSource);
        }
        else
        {
            refusal.Should().BeNull("this case opens with a warning");
            ShouldNotShowTheQuery(sink.Entries.Should().ContainSingle().Which.Message, dataSource);
        }
    }

    [Fact]
    public void R15_the_schema_checks_do_not_show_the_query()
    {
        using var dir = new TempDirectory("metatron-uri-", create: true);
        var supported = SqliteEventStore.MigrationScripts.Count;

        // A version newer than this release reads, opened writable.
        var newerFile = Path.Combine(dir.Path, "newer.db");
        WriteLog(newerFile, events: 2);
        SqliteRaw.Exec(PlaintextFactory(newerFile), $"PRAGMA user_version = {supported + 1};");
        var newer = FileUriOf(newerFile);
        var openNewer = () => OpenStore(Options(newer));
        var newerRefusal = openNewer.Should().Throw<StoreSchemaVersionException>().Which;
        ShouldNotShowTheQuery(newerRefusal.Message, newer);
        newerRefusal.StorePath.Should().Be(FileNamedDataSource.ForMessage(newer));

        // An older version, opened read-only, which never migrates.
        var olderFile = Path.Combine(dir.Path, "older.db");
        WriteLog(olderFile, events: 2);
        SqliteRaw.Exec(PlaintextFactory(olderFile), $"PRAGMA user_version = {supported - 1};");
        var older = FileUriOf(olderFile);
        var openOlder = () => OpenStore(Options(older, readOnly: true));
        var olderRefusal = openOlder.Should().Throw<StoreSchemaVersionException>().Which;
        ShouldNotShowTheQuery(olderRefusal.Message, older);
        olderRefusal.StorePath.Should().Be(FileNamedDataSource.ForMessage(older));

        // Another program's database: a version this release knows and no events table.
        var otherFile = Path.Combine(dir.Path, "other.db");
        SqliteRaw.Exec(PlaintextFactory(otherFile), "CREATE TABLE settings (name TEXT); PRAGMA user_version = 1;");
        var other = FileUriOf(otherFile);
        var openOther = () => OpenStore(Options(other));
        ShouldNotShowTheQuery(openOther.Should().Throw<StoreOpenException>().Which.Message, other);
    }

    // ---- a file: URI data source: the refusals of an open store ------------------------------------------------------

    [Fact]
    public void R16_the_refusal_of_an_append_to_a_read_only_store_does_not_show_the_query()
    {
        using var dir = new TempDirectory("metatron-uri-", create: true);
        var dbFile = Path.Combine(dir.Path, "log.db");
        var dataSource = FileUriOf(dbFile);

        var refusal = AppendToAReadOnlyStore(dbFile, dataSource);

        ShouldNotShowTheQuery(refusal.Message, dataSource);
        refusal.StorePath.Should().Be(FileNamedDataSource.ForMessage(dataSource));
    }

    [Fact]
    public void R17_the_refusals_of_an_open_that_may_not_create_keys_do_not_show_the_query()
    {
        using var dir = new TempDirectory("metatron-uri-", create: true);

        // A provider that cannot look up a key is refused before the file is opened.
        var noLookup = FileUriOf(Path.Combine(dir.Path, "no-lookup.db"));
        var openWithoutLookup = () => OpenStore(Options(noLookup, neverMintKeys: true), chain: new LookupVault().ProviderWithoutLookup());
        ShouldNotShowTheQuery(openWithoutLookup.Should().Throw<InvalidOperationException>().Which.Message, noLookup);

        // A key the log needs is gone from the provider.
        var missingKeyFile = Path.Combine(dir.Path, "missing-key.db");
        var missingKey = FileUriOf(missingKeyFile);
        var refusal = OpenWithAMissingChainKey(missingKeyFile, missingKey);
        ShouldNotShowTheQuery(refusal.Message, missingKey);
        refusal.StorePath.Should().Be(FileNamedDataSource.ForMessage(missingKey));
    }

    [Fact]
    public void R18_the_refusal_of_an_append_after_the_tail_was_deleted_does_not_show_the_query()
    {
        using var dir = new TempDirectory("metatron-uri-", create: true);
        var dbFile = Path.Combine(dir.Path, "log.db");
        var dataSource = FileUriOf(dbFile);

        var refusal = AppendAfterTheTailWasDeleted(dbFile, dataSource);

        ShouldNotShowTheQuery(refusal.Message, dataSource);
        refusal.StorePath.Should().Be(FileNamedDataSource.ForMessage(dataSource));
    }

    [Fact]
    public void R19_an_archive_of_a_file_uri_store_is_refused_before_any_file_is_named_from_the_query()
    {
        // An archive path built from the URI text is a relative path on Linux and macOS, so the working directory is one
        // this fact owns and searches too.
        const int appended = 3;
        using var dir = new TempDirectory("metatron-uri-", create: true);
        using var workingDirectory = new OwnedWorkingDirectory();
        var dataSource = FileUriOf(Path.Combine(dir.Path, "log.db"));
        using var store = OpenStore(Options(dataSource));
        for (var n = 1; n <= appended; n++)
            store.Append(Data(n));

        var archive = () => store.Maintenance.ArchiveSegment(1, appended);

        var refusal = archive.Should().Throw<ArgumentException>().Which;
        refusal.ParamName.Should().Be(nameof(SqliteDatabaseOptions.DataSource));
        refusal.Message.Should().Contain("ArchiveSegment").And.Contain("file:").And.NotContain(Marker);
        foreach (var searched in new[] { dir.Path, workingDirectory.Path })
        {
            Directory.EnumerateFileSystemEntries(searched, "*", SearchOption.AllDirectories)
                .Should().NotContain(entry => entry.Contains(Marker, StringComparison.Ordinal), "the refusal comes before any file is named");
        }
    }

    [SkippableTheory]
    [InlineData("FILE:")]
    [InlineData("File:")]
    public void R25_a_data_source_that_starts_with_the_scheme_in_capitals_is_a_file_name(string scheme)
    {
        // SQLite reads only the lower-case "file:" as a URI, so "FILE:ledger.db" names a file in the working directory.
        Skip.If(OperatingSystem.IsWindows(), "A ':' cannot be part of a Windows file name.");

        const int appended = 3;
        using var workingDirectory = new OwnedWorkingDirectory();
        var dataSource = scheme + "ledger.db";
        var options = new SqliteDatabaseOptions
        {
            DataSource = dataSource,
            Password = "made-up-test-password",
            Pooling = false,
            NetworkProbeForTests = _ => NetworkProbeResult.Local,
        };

        using (var writer = OpenStore(options))
        {
            for (var n = 1; n <= appended; n++)
                writer.Append(Data(n));
        }

        File.Exists(Path.Combine(workingDirectory.Path, dataSource)).Should().BeTrue("the keyed store writes the file of that name");
        Directory.EnumerateFileSystemEntries(workingDirectory.Path)
            .Should().NotContain(entry => entry.Contains("cipher=", StringComparison.Ordinal), "no query is appended to a file name");
        using var store = OpenStore(options);
        var archived = store.Maintenance.ArchiveSegment(1, appended, allowPlaintextExport: true);
        SegmentArchive.Read(archived.Path).Should().HaveCount(appended, "an archive of a file name is not refused as a URI");
    }

    [Fact]
    public void R26_the_inspectors_database_not_found_line_shows_a_pasted_file_uri_without_its_query()
    {
        using var dir = new TempDirectory("metatron-uri-", create: true);
        var pasted = "file:" + ForwardSlashes(Path.Combine(dir.Path, "missing.db")) + "?key=" + Marker;

        var (exit, _, stderr) = Run("stats", pasted);

        exit.Should().Be(ExitCode.DatabaseNotFound, "stderr was: {0}", stderr);
        stderr.Should().Contain(FileNamedDataSource.ForMessage(pasted)).And.NotContain(Marker).And.NotContain("key=");
    }

    [Theory]
    [InlineData("a backslash path")]
    [InlineData("a bare file name")]
    public void R24_a_file_uri_whose_authority_holds_the_query_is_refused_without_showing_it(string typo)
    {
        // SQLite reads a file:// authority up to the next '/'. Written before a backslash path or a bare file name, the
        // authority runs on into the query, and the query here holds a key parameter with a made-up value.
        using var dir = new TempDirectory("metatron-uri-", create: true);
        var dataSource = typo == "a backslash path"
            ? "file://" + Path.Combine(dir.Path, "log.db").Replace('/', '\\') + "?key=" + Marker
            : "file://metatron-typo-" + Guid.NewGuid().ToString("N") + ".db?key=" + Marker;
        var sink = new InMemoryLogSink();
        var options = new SqliteDatabaseOptions { DataSource = dataSource, Pooling = false, AllowUnencryptedAtRest = true, LogSink = sink };

        var refusal = Record.Exception(() => OpenStore(options));

        refusal.Should().NotBeNull("SQLite cannot open a URI with such an authority");
        refusal!.ToString().Should().NotContain(Marker, "the message and any inner exception hold nothing of the query")
            .And.NotContain("key=");
        sink.Entries.Should().NotContain(entry => entry.Message.Contains(Marker, StringComparison.Ordinal));
        refusal.Should().BeOfType<ArgumentException>().Which.ParamName.Should().Be("options");
    }

    // ---- the boundaries: a plain path, and the shown form itself ------------------------------------------------------

    [Fact]
    public void R20_a_plain_path_is_shown_whole_in_the_message_and_the_store_path()
    {
        using var dir = new TempDirectory("metatron-uri-", create: true);
        var readOnlyFile = Path.Combine(dir.Path, "read-only.db");
        var missingKeyFile = Path.Combine(dir.Path, "missing-key.db");
        var truncatedFile = Path.Combine(dir.Path, "truncated.db");

        var readOnly = AppendToAReadOnlyStore(readOnlyFile, readOnlyFile);
        var missingKey = OpenWithAMissingChainKey(missingKeyFile, missingKeyFile);
        var truncated = AppendAfterTheTailWasDeleted(truncatedFile, truncatedFile);

        readOnly.Message.Should().Contain(readOnlyFile);
        readOnly.StorePath.Should().Be(readOnlyFile);
        missingKey.Message.Should().Contain(missingKeyFile);
        missingKey.StorePath.Should().Be(missingKeyFile);
        truncated.Message.Should().Contain(truncatedFile);
        truncated.StorePath.Should().Be(truncatedFile);
    }

    [Theory]
    [InlineData("file:/d/x.db", "file:/d/x.db")]
    [InlineData("file:/d/x.db?note=" + Marker, "file:/d/x.db?...")]
    [InlineData("file:/d/x.db?cache=shared&note=" + Marker, "file:/d/x.db?...")]
    [InlineData("file:/d/x.db#f?note=" + Marker, "file:/d/x.db?...")]
    [InlineData("FILE:/d/x.db?note=" + Marker, "FILE:/d/x.db?...")]
    [InlineData("/d/x?.db", "/d/x?.db")]
    [InlineData("file::memory:?cache=shared", "file::memory:?...")]
    [InlineData(null, null)]
    public void R21_a_data_source_is_shown_up_to_the_query_of_a_file_uri_and_whole_otherwise(string? dataSource, string? shown)
    {
        FileNamedDataSource.ForMessage(dataSource).Should().Be(shown);
        FileNamedDataSource.ForMessage(shown).Should().Be(shown, "the shown form is its own shown form");
    }

    [Fact]
    public void R22_a_refused_file_access_does_not_show_the_query()
    {
        // No store and no real I/O error: an I/O error code is enough for both translations to build their message.
        const string dataSource = "file:/d/x.db?note=" + Marker;
        var failure = new SqliteException("a read of the file failed", SqliteResultCodes.IoError);

        var operation = FileAccessFailure.ForOperation(failure, dataSource);
        var open = FileAccessFailure.ForOpen(failure, dataSource);

        operation.Should().NotBeNull("an I/O error is always a failed access");
        ShouldNotShowTheQuery(operation!.Message, dataSource);
        open.Should().NotBeNull("an I/O error is always a failed access");
        ShouldNotShowTheQuery(open!.Message, dataSource);
    }

    [Fact]
    public void R23_export_refuses_a_staging_file_whose_identity_cannot_be_read_without_advising_its_removal()
    {
        // The staging file cannot be told from the database, so removing it may remove the database.
        using var dir = new TempDirectory("metatron-staging-", create: true);
        var dbFile = Path.Combine(dir.Path, "events.db");
        SeedStore(dbFile, SeededEvents);
        var output = Path.Combine(dir.Path, "report.ndjson");
        var partial = output + ".partial";
        var users = "notes whose identity cannot be read\n"u8.ToArray();
        File.WriteAllBytes(partial, users);

        var (exit, _, stderr) = ExportReadingAnIdentity(dbFile, output, partial, FileEntry.Present(FileKind.FileOrDirectory, id: null));

        exit.Should().Be(ExitCode.UsageError, "stderr was: {0}", stderr);
        File.ReadAllBytes(partial).Should().Equal(users, "nothing was written");
        stderr.Should().Contain(".partial").And.Contain("cannot read the file identity");
        stderr.Should().NotContainEquivalentOf("remove", "the staging file may be the database under another name");
    }

    [Fact]
    public void R27_a_failed_export_that_cannot_delete_its_staging_file_names_the_leftover_on_stderr()
    {
        // Once FILE.partial exists, the setup makes both the rename onto FILE and the delete of FILE.partial fail, as a
        // program holding the file would. On Windows a folder takes FILE's name and FILE.partial turns read-only;
        // elsewhere the output's folder turns read-only, which refuses a rename and a delete in it.
        using var dir = new TempDirectory("metatron-staging-", create: true);
        var dbFile = Path.Combine(dir.Path, "events.db");
        SeedStore(dbFile, SeededEvents);
        var outputFolder = Directory.CreateDirectory(Path.Combine(dir.Path, "out")).FullName;
        var output = Path.Combine(outputFolder, "report.ndjson");
        var partial = output + ".partial";
        try
        {
            var (exit, stdout, stderr) = ExportWhenTheStagingFileExists(dbFile, output, () =>
            {
                if (OperatingSystem.IsWindows())
                {
                    Directory.CreateDirectory(output);
                    File.SetAttributes(partial, FileAttributes.ReadOnly);
                }
                else
                {
                    File.SetUnixFileMode(outputFolder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                }
            });

            exit.Should().Be(ExitCode.Failure, "stderr was: {0}", stderr);
            stdout.Should().BeEmpty();
            stderr.Should().Contain($"could not delete '{partial}'").And.Contain("decoded plaintext");
            File.Exists(partial).Should().BeTrue("the line names a file that is there");
            File.Exists(output).Should().BeFalse("nothing was published");
        }
        finally
        {
            // The setup is undone so the folder can be deleted.
            if (OperatingSystem.IsWindows())
            {
                if (File.Exists(partial))
                    File.SetAttributes(partial, FileAttributes.Normal);
            }
            else
            {
                File.SetUnixFileMode(outputFolder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------

    // Runs `metatron export dbFile --output output` and calls setUp once, at the export's first statement after it created
    // output.partial: the export reads its events lazily, so that is before any rename. SQLite's statement trace on the
    // connection the export reads makes the call.
    private static (int Exit, string Stdout, string Stderr) ExportWhenTheStagingFileExists(string dbFile, string output, Action setUp)
    {
        var options = CliOptions.Parse("export", [dbFile, "--output", output]);
        using var connection = DatabaseOpener.Open(dbFile, password: null);
        var setUpRan = false;
        Exception? setUpFailure = null;
        SQLitePCL.raw.sqlite3_trace(connection.Handle!, (object _, string _) =>
        {
            if (setUpRan || !File.Exists(output + ".partial"))
                return;
            setUpRan = true;
            try
            {
                setUp();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A throw would unwind through SQLite's native frame; it is kept and asserted after the run instead.
                setUpFailure = ex;
            }
        }, null);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exit;
        try
        {
            exit = ExportVerb.Run(connection, dbFile, options, stdout, stderr, sourceEncrypted: false);
        }
        catch (CliError refusal)
        {
            exit = refusal.ExitCode;
            stderr.Write(refusal.Message);
        }

        setUpRan.Should().BeTrue("the export reads its events after it creates the staging file");
        setUpFailure.Should().BeNull();
        return (exit, stdout.ToString(), stderr.ToString());
    }

    // The file: URI of a database path, with a query that holds the marker.
    private static string FileUriOf(string dbFile) => "file:" + ForwardSlashes(dbFile) + "?note=" + Marker;

    private static string ForwardSlashes(string path) => path.Replace('\\', '/');

    // The text names the data source as FileNamedDataSource.ForMessage shows it, and holds nothing of its query.
    private static void ShouldNotShowTheQuery(string text, string dataSource) =>
        text.Should().Contain(FileNamedDataSource.ForMessage(dataSource)).And.NotContain(Marker);

    // A plaintext store with no connection pool; the network probe reads the path as local, so it logs nothing.
    private static SqliteDatabaseOptions Options(string dataSource, bool readOnly = false, bool neverMintKeys = false) => new()
    {
        DataSource = dataSource,
        Pooling = false,
        AllowUnencryptedAtRest = true,
        ReadOnly = readOnly,
        NeverMintKeys = neverMintKeys,
        NetworkProbeForTests = _ => NetworkProbeResult.Local,
    };

    private static SqliteEventStore OpenStore(SqliteDatabaseOptions options, IKeyProvider? chain = null, IKeyProvider? payload = null) =>
        new(new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: chain, payloadKeyProvider: payload);

    private static EventData Data(int n) => new() { StreamId = "s", Kind = "test.n.v1", Payload = $$"""{"n":{{n}}}""", SchemaVersion = 1 };

    // A log of `events` events at the plain path `dbFile`, written and closed.
    private static void WriteLog(string dbFile, int events, SqliteJournalMode journal = SqliteJournalMode.Wal)
    {
        using var writer = OpenStore(new SqliteDatabaseOptions
        {
            DataSource = dbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            JournalMode = journal,
        });
        for (var n = 1; n <= events; n++)
            writer.Append(Data(n));
    }

    // Writes a log at `dbFile`, opens it read-only through `dataSource`, and returns the refusal of an append.
    private static StoreReadOnlyException AppendToAReadOnlyStore(string dbFile, string dataSource)
    {
        WriteLog(dbFile, events: 3);
        using var store = OpenStore(Options(dataSource, readOnly: true));
        return store.Invoking(s => s.Append(Data(4))).Should().Throw<StoreReadOnlyException>().Which;
    }

    // Writes a keyed log at `dbFile`, removes its chain key from the provider, and returns the refusal of an open through
    // `dataSource` that may not create keys.
    private static StoreKeyMissingException OpenWithAMissingChainKey(string dbFile, string dataSource)
    {
        var vault = new LookupVault();
        using (var writer = OpenStore(Options(dbFile), vault.Provider(), vault.Provider()))
            writer.Append(Data(1));
        vault.Remove(SqliteEventStore.ChainKeyName);

        var open = () => OpenStore(Options(dataSource, neverMintKeys: true), vault.Provider(), vault.Provider());
        return open.Should().Throw<StoreKeyMissingException>().Which;
    }

    // Writes five events at `dbFile`, deletes the last two outside the store, and returns the refusal of the next append
    // through `dataSource`: the head anchor still names event 5.
    private static StoreChainMismatchException AppendAfterTheTailWasDeleted(string dbFile, string dataSource)
    {
        WriteLog(dbFile, events: 5);
        SqliteRaw.Exec(PlaintextFactory(dbFile), "DELETE FROM events WHERE sequence > 3;");
        using var store = OpenStore(Options(dataSource));
        return store.Invoking(s => s.Append(Data(6))).Should().Throw<StoreChainMismatchException>().Which;
    }

    // Runs export to `output` on the inspector's own connection, as InspectorIdentityAndSnapshotTests.ExportWithFileIdentity
    // does, with the file identity of `file` read as `entry` (matched by file name, because the export reads some paths
    // resolved) and every other identity read from disk. A refusal's message goes to stderr, as the CLI entry point prints it.
    private static (int Exit, string Stdout, string Stderr) ExportReadingAnIdentity(string dbFile, string output, string file, FileEntry entry)
    {
        var name = Path.GetFileName(file);
        FileEntry ReadEntry(string path) => string.Equals(Path.GetFileName(path), name, StringComparison.Ordinal) ? entry : FileIdentity.Read(path);

        var options = CliOptions.Parse("export", [dbFile, "--output", output]);
        using var connection = DatabaseOpener.Open(dbFile, password: null);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            var exit = ExportVerb.Run(connection, dbFile, options, stdout, stderr, sourceEncrypted: false, ReadEntry);
            return (exit, stdout.ToString(), stderr.ToString());
        }
        catch (CliError refusal)
        {
            return (refusal.ExitCode, stdout.ToString(), stderr.ToString() + refusal.Message);
        }
    }

    // A fresh folder set as the process's working directory, and the earlier working directory put back on dispose.
    private sealed class OwnedWorkingDirectory : IDisposable
    {
        private readonly TempDirectory _folder = new("metatron-cwd-", create: true);
        private readonly string _previous = Environment.CurrentDirectory;

        public OwnedWorkingDirectory() => Environment.CurrentDirectory = _folder.Path;

        public string Path => _folder.Path;

        public void Dispose()
        {
            Environment.CurrentDirectory = _previous;
            _folder.Dispose();
        }
    }

    // Creates `link` as a symbolic link to `target`, or returns false when this account may not create one.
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
}
