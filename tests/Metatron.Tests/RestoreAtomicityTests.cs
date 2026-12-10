using System.Buffers.Binary;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Security.Cryptography;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Microsoft.Data.Sqlite;
using static Metatron.Tests.Fakes.ReplicationFixture;

namespace Metatron.Tests;

/// <summary>
/// A restore from a replication archive changes the target only by placing a whole, checked database there. A base put
/// that fails leaves no base in its generation, so restore passes over that generation. A restore that refuses, fails or
/// is cancelled leaves the target as it was: absent when it was absent, its database and -wal unchanged when it existed,
/// and every write it held still in it when the restore stops after its sidecars are deleted. The boundaries of each
/// refusal are asserted on both sides: an empty base or one shorter than a page against a page and a whole one, a
/// manifest head one above the restored head against equal and one below, frames one frame short of the manifest's
/// extent against frames at and past it, a 0-byte -wal beside a target that does not open against a 1-byte one. A
/// generation whose frames are lost or damaged refuses even when no event was lost with them, frames a rolled-back batch
/// left after the last commit do not refuse it, and a manifest whose second field or extent is damaged refuses.
/// </summary>
public sealed class RestoreAtomicityTests
{
    // The stored layout of a FileSystemReplicationSink generation folder.
    private const string BaseFileName = "base.db";
    private const string FramesFileName = "frames.wal";
    private const string ManifestFileName = "manifest";

    // The staging names an earlier version's restore wrote beside its target.
    private const string LegacyStagingSuffix = ".partial";

    // The file name every fact gives the restore target, inside a folder of its own.
    private const string TargetName = "restored.db";

    // The events in a hand-built base, which holds them without any -wal.
    private const int BaseEvents = 3;

    // The bytes a snapshot stream delivers before it fails, and the size of a target file that is not a database.
    private const int CutOffBytes = 4096;

    // SQLite's smallest page size (its file format, "Page Size"): no database file is shorter.
    private const int SmallestPageBytes = 512;

    // SQLite's file format ("The WAL File Format"): a write-ahead log is a 32-byte header, which holds the page size at
    // bytes 8 to 11, big-endian, and then frames, each a 24-byte frame header and one page.
    private const int WalHeaderBytes = 32;
    private const int WalFrameHeaderBytes = 24;

    // SQLite's largest page size (its file format, "Page Size").
    private const int LargestPageBytes = 65536;

    // MAX_PATH: the longest full path a Win32 file call takes without the long-path prefix.
    private const int WindowsMaxPath = 260;

    private const string WindowsOnlyLongPath = "Windows only: MAX_PATH and the long-path prefix are Windows' own.";

    private const string WindowsOnly =
        "Windows only: a pooled SQLite handle keeps its file from being renamed or deleted only on Windows.";

    /// <summary>Where a restore fails before it places anything at the target.</summary>
    public enum RestoreFault
    {
        /// <summary>The base stream fails halfway through the copy.</summary>
        BaseStreamCutOff,

        /// <summary>The sink fails to read the generation's frames.</summary>
        FramesReadFails,

        /// <summary>The sink fails to read the generation's manifest.</summary>
        ManifestReadFails,

        /// <summary>The OnConnectionOpened hook fails on every connection that is not the target's.</summary>
        WorkingOpenHookFails,
    }

    /// <summary>What the newest generation's base.db holds.</summary>
    public enum StoredBase
    {
        /// <summary>No bytes.</summary>
        Empty,

        /// <summary>The first byte of a whole base.</summary>
        OneByte,

        /// <summary>The first bytes of a whole base, one byte short of SQLite's smallest page.</summary>
        OneByteShortOfAPage,

        /// <summary>The first bytes of a whole base, as many as SQLite's smallest page.</summary>
        OnePage,

        /// <summary>A whole checkpointed database.</summary>
        Whole,
    }

    /// <summary>What sits at the target path beside a -wal from another database.</summary>
    public enum TargetFile
    {
        /// <summary>No file.</summary>
        Absent,

        /// <summary>A file of no bytes.</summary>
        Empty,
    }

    /// <summary>Options a restore refuses before it writes anything.</summary>
    public enum EarlyRefusal
    {
        /// <summary>A replication sink with a journal mode other than WAL.</summary>
        JournalModeDelete,

        /// <summary>Read-only options.</summary>
        ReadOnly,

        /// <summary>A <c>file:</c> URI as the data source.</summary>
        FileUri,

        /// <summary>No password and no raw key, with unencrypted files not allowed.</summary>
        NoKey,
    }

    /// <summary>How far the newest generation's frames reach against the extent its manifest records.</summary>
    public enum FrameExtent
    {
        /// <summary>The frames file is cut one frame short of the extent.</summary>
        OneFrameShort,

        /// <summary>The frames file ends at the extent.</summary>
        AtTheManifest,

        /// <summary>The frames file holds one frame past the extent.</summary>
        OneFramePast,
    }

    [Fact]
    public async Task R01_a_base_put_whose_snapshot_fails_partway_rethrows_and_leaves_no_file_in_its_generation()
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sinkRoot = Path.Combine(root.Path, "replica");
        var sink = new FileSystemReplicationSink(sinkRoot);
        var generation = GenerationId(1);
        await using var snapshot = new CutOffStream(new byte[CutOffBytes]);

        var put = async () => await sink.PutBaseAsync(generation, snapshot);

        (await put.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(snapshot.Failure, "the snapshot's own failure reaches the caller");
        EntriesOf(Path.Combine(sinkRoot, generation)).Should().BeEmpty("a put that failed leaves no base.db and no other file");
    }

    [Fact]
    public async Task R02_a_newer_generation_whose_base_put_failed_is_passed_over_for_the_complete_one()
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sink = new FileSystemReplicationSink(Path.Combine(root.Path, "replica"));
        var keys = new InMemoryKeyProvider();
        var source = await ReplicateAsync(Path.Combine(root.Path, "source.db"), sink, keys, eventCount: 4);

        var generations = await sink.ListGenerationsAsync();
        var next = GenerationId(long.Parse(generations[^1], CultureInfo.InvariantCulture) + 1);
        await using (var snapshot = new CutOffStream(new byte[CutOffBytes]))
        {
            var put = async () => await sink.PutBaseAsync(next, snapshot);
            await put.Should().ThrowAsync<IOException>("precondition: the put of the newer generation fails partway");
        }

        var target = NewTarget(root);
        (await SqliteEventStore.RestoreFromArchiveAsync(Options(target, sink)))
            .Should().BeTrue("the archive holds a complete generation below the failed one");

        using var reopened = Reopen(target, keys);
        reopened.ReadFrom(0).Should().Equal(source, "the restore holds the complete generation's events");
        reopened.VerifyIntegrity().IsValid.Should().BeTrue("the restored chain verifies");
    }

    [Fact]
    public async Task R03_a_generation_short_of_its_manifest_refuses_and_leaves_the_target_folder_as_it_was()
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var manifestHead = BaseEvents + 2;
        var sink = await OneGenerationArchiveAsync(CheckpointedBase(BaseEvents).Bytes, manifestHead);
        var target = NewTarget(root);

        var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(Options(target, sink));

        var refusal = (await restore.Should().ThrowAsync<IncompleteRestoreException>()).Which;
        EntriesOf(Path.GetDirectoryName(target)!).Should().BeEmpty("a refused restore writes no database, no -wal and no other file");
        refusal.Message.Should().ContainAll(
            "incomplete or stale", $"head sequence {BaseEvents}", $"expects head {manifestHead}", "Nothing was written");
    }

    [Fact]
    public async Task R04_a_short_generation_refused_over_an_existing_target_leaves_its_database_and_wal_unchanged()
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sink = await OneGenerationArchiveAsync(CheckpointedBase(BaseEvents).Bytes, BaseEvents + 1);
        var target = NewTarget(root);
        CloseStoreWithEvents(target, "target", eventCount: 2);
        var wal = SqliteWal(target);
        await File.WriteAllBytesAsync(wal, [0x01]);
        var databaseBefore = Sha256OrAbsent(target);
        var walBefore = Sha256OrAbsent(wal);

        var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(Options(target, sink));

        await restore.Should().ThrowAsync<IncompleteRestoreException>();
        Sha256OrAbsent(target).Should().Be(databaseBefore, "a refused restore never replaces the target's database");
        Sha256OrAbsent(wal).Should().Be(walBefore, "a refused restore never deletes or changes the target's -wal");
    }

    [Theory]
    [InlineData(RestoreFault.BaseStreamCutOff)]
    [InlineData(RestoreFault.FramesReadFails)]
    [InlineData(RestoreFault.ManifestReadFails)]
    [InlineData(RestoreFault.WorkingOpenHookFails)]
    public async Task R05a_a_failure_while_the_generation_is_read_or_checked_leaves_no_database_at_the_target(RestoreFault fault)
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var archive = await OneGenerationArchiveAsync(CheckpointedBase(BaseEvents).Bytes, BaseEvents);
        var target = NewTarget(root);
        var failure = new IOException("The test's injected failure.");
        var options = new SqliteDatabaseOptions
        {
            DataSource = target,
            Password = Password,
            Pooling = false,
            ReplicationSink = new FailingSink(archive, fault, failure),
            // The working copy restore opens has a name of its own; the target's name is the only one this hook lets
            // through, so the hook fails on any open of a file other than the target.
            OnConnectionOpened = connection =>
            {
                if (fault == RestoreFault.WorkingOpenHookFails && Path.GetFileName(connection.DataSource) != TargetName)
                    throw failure;
            },
        };

        var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(options);

        (await restore.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure, "the failure reaches the caller unchanged");
        ShouldHoldNoDatabaseFiles(target, "a restore that failed places nothing at the target");
    }

    [Theory]
    [InlineData(ReplicaRestore.RestoreStep.StageWritten)]
    [InlineData(ReplicaRestore.RestoreStep.StageFolded)]
    [InlineData(ReplicaRestore.RestoreStep.TargetFolded)]
    [InlineData(ReplicaRestore.RestoreStep.TargetCleared)]
    public async Task R05b_a_restore_stopped_at_any_step_before_its_rename_leaves_no_database_at_the_target(string step)
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sink = new FileSystemReplicationSink(Path.Combine(root.Path, "replica"));
        await ReplicateAsync(Path.Combine(root.Path, "source.db"), sink, new InMemoryKeyProvider(), eventCount: 3);
        var target = NewTarget(root);
        var death = new IOException("The test's stand-in for a process that dies at this step.");
        var options = new SqliteDatabaseOptions
        {
            DataSource = target,
            Password = Password,
            Pooling = false,
            ReplicationSink = sink,
            RestoreStepForTests = reached =>
            {
                if (reached == step)
                    throw death;
            },
        };

        var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(options);

        (await restore.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(death, "the restore reached the step and stopped there");
        ShouldHoldNoDatabaseFiles(target, "a restore stopped before its rename places nothing at the target");
    }

    [Fact]
    public async Task R06_a_restore_stopped_after_the_target_sidecars_are_deleted_leaves_the_target_with_every_event_it_held()
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sink = new FileSystemReplicationSink(Path.Combine(root.Path, "replica"));
        await ReplicateAsync(Path.Combine(root.Path, "source.db"), sink, new InMemoryKeyProvider(), eventCount: 4);
        var target = NewTarget(root);
        var targetKeys = new InMemoryKeyProvider();
        var held = CopyOpenStoreFiles(Path.Combine(root.Path, "other.db"), target, targetKeys, eventCount: 3);
        new FileInfo(SqliteWal(target)).Length.Should().BeGreaterThan(0, "precondition: the target's -wal holds commits past its last checkpoint");
        var death = new IOException("The test's stand-in for a process that dies between the sidecar deletes and the rename.");
        var options = new SqliteDatabaseOptions
        {
            DataSource = target,
            Password = Password,
            Pooling = false,
            ReplicationSink = sink,
            RestoreStepForTests = reached =>
            {
                if (reached == ReplicaRestore.RestoreStep.TargetCleared)
                    throw death;
            },
        };

        var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(options);

        (await restore.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(death, "the restore stopped after the target's sidecars were deleted");
        // At this step the sidecars are gone, so the events the reopen reads come from the target's file alone.
        new[] { SqliteWal(target), target + "-shm", target + "-journal" }.Where(File.Exists)
            .Should().BeEmpty("the restore stopped after it deleted the target's sidecars");
        using var reopened = Reopen(target, targetKeys);
        reopened.ReadFrom(0).Should().Equal(held, "the target's commits were folded into its file before its -wal was deleted");
        reopened.VerifyIntegrity().IsValid.Should().BeTrue("the target's chain verifies");
    }

    [Fact]
    public async Task R07_an_existing_target_whose_wal_holds_commits_is_replaced_by_the_complete_restore()
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sink = new FileSystemReplicationSink(Path.Combine(root.Path, "replica"));
        var keys = new InMemoryKeyProvider();
        var archived = await ReplicateAsync(Path.Combine(root.Path, "source.db"), sink, keys, eventCount: 4);
        var target = NewTarget(root);
        CopyOpenStoreFiles(Path.Combine(root.Path, "other.db"), target, new InMemoryKeyProvider(), eventCount: 2);
        new FileInfo(SqliteWal(target)).Length.Should().BeGreaterThan(0, "precondition: the target's -wal holds commits past its last checkpoint");

        (await SqliteEventStore.RestoreFromArchiveAsync(Options(target, sink)))
            .Should().BeTrue("the archive holds a complete generation");

        using var reopened = Reopen(target, keys);
        reopened.ReadFrom(0).Should().Equal(archived, "the target holds the archive's events, not the ones it held before");
        reopened.VerifyIntegrity().IsValid.Should().BeTrue("the restored chain verifies");
    }

    [Fact]
    public async Task R08a_a_replicating_store_ships_a_base_with_bytes_at_open_and_after_a_rotation()
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sinkRoot = Path.Combine(root.Path, "replica");
        var sink = new FileSystemReplicationSink(sinkRoot);

        await ReplicateAsync(Path.Combine(root.Path, "source.db"), sink, new InMemoryKeyProvider(), eventCount: 2);

        var generations = await sink.ListGenerationsAsync();
        generations.Should().HaveCountGreaterThanOrEqualTo(2, "the open ships a first base and the close rotates to another");
        new FileInfo(Path.Combine(sinkRoot, generations[0], BaseFileName)).Length
            .Should().BeGreaterThan(0, "the base a fresh store ships at open holds bytes");
        new FileInfo(Path.Combine(sinkRoot, generations[1], BaseFileName)).Length
            .Should().BeGreaterThan(0, "the base shipped right after a rotation holds bytes");
    }

    [Theory]
    [InlineData(StoredBase.Empty)]
    [InlineData(StoredBase.OneByte)]
    [InlineData(StoredBase.OneByteShortOfAPage)]
    [InlineData(StoredBase.OnePage)]
    [InlineData(StoredBase.Whole)]
    public async Task R08b_a_newest_base_without_a_manifest_restores_only_when_it_is_a_whole_database(StoredBase stored)
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var archived = CheckpointedBase(BaseEvents);
        archived.Bytes.Length.Should().BeGreaterThan(SmallestPageBytes, "precondition: a whole base is longer than one smallest page");
        var keptBytes = stored switch
        {
            StoredBase.Empty => 0,
            StoredBase.OneByte => 1,
            StoredBase.OneByteShortOfAPage => SmallestPageBytes - 1,
            StoredBase.OnePage => SmallestPageBytes,
            _ => archived.Bytes.Length,
        };
        // Planted on disk, as an earlier version's cut-off put left it.
        var sinkRoot = Path.Combine(root.Path, "replica");
        var generationFolder = Path.Combine(sinkRoot, GenerationId(1));
        Directory.CreateDirectory(generationFolder);
        await File.WriteAllBytesAsync(Path.Combine(generationFolder, BaseFileName), archived.Bytes[..keptBytes]);
        var target = NewTarget(root);

        var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(Options(target, new FileSystemReplicationSink(sinkRoot)));

        switch (stored)
        {
            case StoredBase.Empty:
                var empty = (await restore.Should().ThrowAsync<IncompleteRestoreException>("an empty base holds no database")).Which;
                empty.Message.Should().ContainAll("base empty", "Nothing was written");
                break;
            case StoredBase.OneByte or StoredBase.OneByteShortOfAPage:
                // Shorter than any page, so the base is refused by its length before any open.
                var tooShort = (await restore.Should().ThrowExactlyAsync<StoreOpenException>("a file shorter than one page is not a database")).Which;
                tooShort.Failure.Should().Be(StoreOpenFailure.NotADatabaseOrWrongKey);
                tooShort.InnerException.Should().BeNull("the base was refused before SQLite opened it");
                tooShort.Message.Should().ContainAll("could not open its base", "Nothing was written");
                break;
            case StoredBase.OnePage:
                // Long enough to be tried, so SQLite's open is what refuses it.
                var thrown = await Record.ExceptionAsync(restore);
                thrown.Should().NotBeNull("one page cut from a longer database does not open")
                    .And.Match<Exception>(
                        e => e is SqliteException || (e is StoreOpenException && e.InnerException is StoreOpenException),
                        "SQLite's open, or the store's open it reports, refuses the file");
                break;
            default:
                (await restore()).Should().BeTrue("a whole base restores");
                ReadUnkeyed(target).Should().Equal(archived.Events, "the restore holds the base's events");
                return;
        }

        File.Exists(target).Should().BeFalse("a refused restore places no database at the target");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task R09_a_manifest_head_above_the_restored_head_refuses_and_one_at_or_below_it_restores(int manifestAboveHead)
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var archived = CheckpointedBase(BaseEvents);
        var sink = await OneGenerationArchiveAsync(archived.Bytes, BaseEvents + manifestAboveHead);
        var target = NewTarget(root);

        var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(Options(target, sink));

        if (manifestAboveHead > 0)
        {
            await restore.Should().ThrowAsync<IncompleteRestoreException>("the restored head is one below the manifest head");
            File.Exists(target).Should().BeFalse("a refused restore places no database at the target");
            return;
        }

        (await restore()).Should().BeTrue("the manifest head is a floor the restored head meets");
        ReadUnkeyed(target).Should().Equal(archived.Events, "the restore holds the base's events");
    }

    [Fact]
    public async Task R10_a_restore_cancelled_while_it_copies_the_base_leaves_the_target_folder_as_it_was()
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        using var cancel = new CancellationTokenSource();
        var archive = await OneGenerationArchiveAsync(CheckpointedBase(BaseEvents).Bytes, manifestHead: null);
        var target = NewTarget(root);

        var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(Options(target, new CancellingSink(archive, cancel)), cancel.Token);

        await restore.Should().ThrowAsync<OperationCanceledException>("the token was cancelled while the base was copied");
        EntriesOf(Path.GetDirectoryName(target)!).Should().BeEmpty("a cancelled restore leaves no database, no -wal and no other file");
    }

    [SkippableFact]
    public async Task R11_two_pooled_restores_in_a_row_each_leave_only_the_database_in_their_folder()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), WindowsOnly);
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sink = new FileSystemReplicationSink(Path.Combine(root.Path, "replica"));
        await ReplicateAsync(Path.Combine(root.Path, "source.db"), sink, new InMemoryKeyProvider(), eventCount: 3);

        foreach (var folder in new[] { "first", "second" })
        {
            var target = Path.Combine(root.Path, folder, TargetName);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            // Pooling is left at its default, true.
            var options = new SqliteDatabaseOptions { DataSource = target, Password = Password, ReplicationSink = sink };

            (await SqliteEventStore.RestoreFromArchiveAsync(options)).Should().BeTrue($"the {folder} restore completes");
            EntriesOf(Path.GetDirectoryName(target)!).Should().Equal(new[] { TargetName }, $"the {folder} restore leaves only the database");
        }
    }

    [Fact]
    public void R12_options_for_a_working_file_carry_every_setting_but_the_data_source_and_pooling()
    {
        var properties = typeof(SqliteDatabaseOptions).GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        var fresh = new SqliteDatabaseOptions { DataSource = "caller.db" };
        var caller = new SqliteDatabaseOptions { DataSource = "caller.db" };
        foreach (var property in properties.Where(p => p.Name != nameof(SqliteDatabaseOptions.DataSource)))
        {
            // Pooling is set to true, the one value that shows the working file turns it off.
            var value = property.Name == nameof(SqliteDatabaseOptions.Pooling) ? true : NonDefaultValue(property, fresh);
            property.SetValue(caller, value);
        }

        foreach (var property in properties.Where(p => p.Name is not (nameof(SqliteDatabaseOptions.DataSource) or nameof(SqliteDatabaseOptions.Pooling))))
            property.GetValue(caller).Should().NotBe(property.GetValue(fresh), $"precondition: {property.Name} holds a value other than its default");

        var working = caller.ForWorkingFile("working.db");

        working.DataSource.Should().Be("working.db", "the working file has its own name");
        working.Pooling.Should().BeFalse("a pooled handle would outlive the working file's connection");
        foreach (var property in properties.Where(p => p.Name is not (nameof(SqliteDatabaseOptions.DataSource) or nameof(SqliteDatabaseOptions.Pooling))))
        {
            var expected = property.GetValue(caller);
            var actual = property.GetValue(working);
            if (property.PropertyType.IsValueType)
                actual.Should().Be(expected, $"{property.Name} is carried over");
            else
                actual.Should().BeSameAs(expected, $"{property.Name} is carried over as the same instance");
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task R13_a_target_that_does_not_open_refuses_the_restore_only_when_its_wal_holds_bytes(int walBytes)
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var archived = CheckpointedBase(BaseEvents);
        var sink = await OneGenerationArchiveAsync(archived.Bytes, BaseEvents);
        var target = NewTarget(root);
        var notADatabase = new byte[CutOffBytes];
        Array.Fill(notADatabase, (byte)0x5A);
        await File.WriteAllBytesAsync(target, notADatabase);
        var wal = SqliteWal(target);
        await File.WriteAllBytesAsync(wal, notADatabase[..walBytes]);
        var databaseBefore = Sha256OrAbsent(target);
        var walBefore = Sha256OrAbsent(wal);

        var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(Options(target, sink));

        if (walBytes == 0)
        {
            (await restore()).Should().BeTrue("an empty -wal holds no writes, so nothing needs folding");
            ReadUnkeyed(target).Should().Equal(archived.Events, "the restore holds the base's events");
            return;
        }

        var refusal = (await restore.Should().ThrowExactlyAsync<InvalidOperationException>(
            "the -wal may hold writes that a target which does not open cannot take")).Which;
        refusal.Message.Should().ContainAll(Path.GetFileName(wal), "could not fold into", "still holds every write");
        Sha256OrAbsent(target).Should().Be(databaseBefore, "the refused restore leaves the target's file as it was");
        Sha256OrAbsent(wal).Should().Be(walBefore, "the refused restore leaves the target's -wal as it was");
    }

    [Fact]
    public async Task R13b_a_target_whose_password_is_wrong_keeps_its_committed_frames_when_the_restore_refuses()
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sink = await OneGenerationArchiveAsync(CheckpointedBase(BaseEvents).Bytes, BaseEvents);
        var target = NewTarget(root);
        const string otherPassword = "other-pw";
        const int rows = 3;
        var source = Path.Combine(root.Path, "other.db");
        using (var writer = new SqliteConnectionFactory(PasswordOptions(source, otherPassword)).Open())
        {
            using var write = writer.CreateCommand();
            // A table and its rows, committed to the -wal and not yet checkpointed into the file.
            write.CommandText = "CREATE TABLE kept (n INTEGER NOT NULL);";
            write.ExecuteNonQuery();
            for (var i = 0; i < rows; i++)
            {
                write.CommandText = string.Create(CultureInfo.InvariantCulture, $"INSERT INTO kept (n) VALUES ({i});");
                write.ExecuteNonQuery();
            }

            LockFreeCopy.Copy(source, target);
            LockFreeCopy.Copy(SqliteWal(source), SqliteWal(target));
        }

        var wal = SqliteWal(target);
        new FileInfo(wal).Length.Should().BeGreaterThan(0, "precondition: the target's -wal holds committed frames");
        var databaseBefore = Sha256OrAbsent(target);
        var walBefore = Sha256OrAbsent(wal);

        var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(Options(target, sink));

        var refusal = (await restore.Should().ThrowExactlyAsync<InvalidOperationException>(
            "the target does not open with the restore's password, so its -wal cannot be folded")).Which;
        refusal.Message.Should().ContainAll(Path.GetFileName(wal), "could not fold into", "still holds every write");
        Sha256OrAbsent(target).Should().Be(databaseBefore, "the refused restore leaves the target's file as it was");
        Sha256OrAbsent(wal).Should().Be(walBefore, "the refused open leaves the target's committed frames as they were");
        using var reader = new SqliteConnectionFactory(PasswordOptions(target, otherPassword)).Open();
        using var count = reader.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM kept;";
        Convert.ToInt64(count.ExecuteScalar(), CultureInfo.InvariantCulture)
            .Should().Be(rows, "the target opens with its own password and holds every row it held");
    }

    [Fact]
    public async Task R14_a_read_held_on_the_restored_copy_refuses_the_restore_and_leaves_no_database()
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sinkRoot = Path.Combine(root.Path, "replica");
        var sink = new FileSystemReplicationSink(sinkRoot);
        await ReplicateAsync(Path.Combine(root.Path, "source.db"), sink, new InMemoryKeyProvider(), eventCount: 3);
        var newest = await DropClosingGenerationAsync(sink, sinkRoot);
        File.Exists(Path.Combine(sinkRoot, newest, FramesFileName)).Should().BeTrue("precondition: the newest generation carries frames to fold");
        var target = NewTarget(root);

        SqliteConnection? reader = null;
        SqliteTransaction? heldRead = null;
        var options = new SqliteDatabaseOptions
        {
            DataSource = target,
            Password = Password,
            Pooling = false,
            ReplicationSink = sink,
            // No busy wait: the fold reports the held read at once instead of after the default timeout.
            BusyTimeoutMs = 0,
            // On the first open of a file other than the target, a second connection to that same file starts a read
            // and keeps it, as a hook that holds its own connection would.
            OnConnectionOpened = connection =>
            {
                if (reader is not null || Path.GetFileName(connection.DataSource) == TargetName)
                    return;
                reader = new SqliteConnectionFactory(Options(connection.DataSource)).Open();
                heldRead = reader.BeginTransaction(deferred: true);
                using var read = reader.CreateCommand();
                read.Transaction = heldRead;
                // A deferred transaction takes its snapshot at its first read and holds it until it ends.
                read.CommandText = "SELECT COUNT(*) FROM sqlite_master;";
                read.ExecuteScalar();
            },
        };

        try
        {
            var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(options);

            var refusal = (await restore.Should().ThrowExactlyAsync<InvalidOperationException>(
                "the held read keeps the restored copy's frames from being folded into one file")).Which;
            refusal.Message.Should().ContainAll("could not fold", "Nothing was written");
            File.Exists(target).Should().BeFalse("a refused restore places no database at the target");
        }
        finally
        {
            heldRead?.Dispose();
            reader?.Dispose();
        }
    }

    [Fact]
    public async Task R15_files_a_dead_run_left_beside_the_target_are_neither_read_nor_removed()
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sinkRoot = Path.Combine(root.Path, "replica");
        var sink = new FileSystemReplicationSink(sinkRoot);
        var keys = new InMemoryKeyProvider();
        var archived = await ReplicateAsync(Path.Combine(root.Path, "source.db"), sink, keys, eventCount: 3);
        var generations = await sink.ListGenerationsAsync();
        File.Exists(Path.Combine(sinkRoot, generations[^1], FramesFileName)).Should().BeFalse("precondition: the newest generation is a base alone");

        // Another store's database and -wal, with events of its own, under a staging name a dead run could have left: the
        // target's name, a random part and ".tmp", as DurableFileSystem.TempSiblingPath forms it.
        var target = NewTarget(root);
        var leftBase = target + "." + Path.GetRandomFileName() + ".tmp";
        var leftWal = SqliteWal(leftBase);
        var planted = CopyOpenStoreFiles(Path.Combine(root.Path, "other.db"), leftBase, keys, eventCount: 2);
        planted.Should().NotEqual(archived, "precondition: the planted pair holds a history the archive does not");
        var leftBaseBefore = Sha256OrAbsent(leftBase);
        var leftWalBefore = Sha256OrAbsent(leftWal);

        (await SqliteEventStore.RestoreFromArchiveAsync(Options(target, sink))).Should().BeTrue("the archive holds a complete generation");

        using (var reopened = Reopen(target, keys))
            reopened.ReadFrom(0).Should().Equal(archived, "the restore holds the archive's events, not the planted pair's");
        Sha256OrAbsent(leftBase).Should().Be(leftBaseBefore, "a file the restore did not make is left as it was");
        Sha256OrAbsent(leftWal).Should().Be(leftWalBefore, "a file the restore did not make is left as it was");
    }

    [Theory]
    [InlineData(TargetFile.Absent)]
    [InlineData(TargetFile.Empty)]
    public async Task R16a_a_restore_stopped_after_the_sidecars_are_deleted_never_leaves_the_other_wal_as_a_database(TargetFile targetFile)
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sink = await OneGenerationArchiveAsync(CheckpointedBase(BaseEvents).Bytes, BaseEvents);
        var target = NewTarget(root);
        CopyOpenStoreFiles(Path.Combine(root.Path, "other.db"), target, new InMemoryKeyProvider(), eventCount: 2);
        new FileInfo(SqliteWal(target)).Length.Should().BeGreaterThan(0, "precondition: the -wal holds a table and rows");
        File.Delete(target);
        if (targetFile == TargetFile.Empty)
            await File.WriteAllBytesAsync(target, []);
        var databaseBefore = Sha256OrAbsent(target);
        var death = new IOException("The test's stand-in for a process that dies between the sidecar deletes and the rename.");
        var options = new SqliteDatabaseOptions
        {
            DataSource = target,
            Password = Password,
            Pooling = false,
            ReplicationSink = sink,
            RestoreStepForTests = reached =>
            {
                if (reached == ReplicaRestore.RestoreStep.TargetCleared)
                    throw death;
            },
        };

        var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(options);

        (await restore.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(death, "the restore stopped after the target's sidecars were deleted");
        // Absent stays absent and the 0-byte file stays 0 bytes: neither is a database with the -wal's table in it.
        Sha256OrAbsent(target).Should().Be(databaseBefore, "nothing opened the target and made the -wal's table and rows its own");
    }

    [Theory]
    [InlineData(TargetFile.Absent)]
    [InlineData(TargetFile.Empty)]
    public async Task R16b_a_wal_beside_an_absent_or_empty_target_database_does_not_reach_the_restored_one(TargetFile targetFile)
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var archived = CheckpointedBase(BaseEvents);
        var sink = await OneGenerationArchiveAsync(archived.Bytes, BaseEvents);
        var target = NewTarget(root);
        CopyOpenStoreFiles(Path.Combine(root.Path, "other.db"), target, new InMemoryKeyProvider(), eventCount: 2);
        new FileInfo(SqliteWal(target)).Length.Should().BeGreaterThan(0, "precondition: the -wal holds a table and rows");
        File.Delete(target);
        if (targetFile == TargetFile.Empty)
            await File.WriteAllBytesAsync(target, []);

        (await SqliteEventStore.RestoreFromArchiveAsync(Options(target, sink))).Should().BeTrue("the archive holds a complete generation");

        ReadUnkeyed(target).Should().Equal(archived.Events, "the restore holds the base's events and nothing from the other -wal");
    }

    [Fact]
    public async Task R17_a_generation_that_lost_the_frames_of_a_full_truncation_refuses_and_leaves_no_database()
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sinkRoot = Path.Combine(root.Path, "replica");
        var sink = new FileSystemReplicationSink(sinkRoot);
        var keys = new InMemoryKeyProvider();
        await ArchiveAFullTruncationAsync(Path.Combine(root.Path, "source.db"), sink, keys);
        var newest = await DropClosingGenerationAsync(sink, sinkRoot);

        // With every frame, the restored log refuses a second create of the stream, because the floor came back.
        var whole = Path.Combine(root.Path, "whole.db");
        (await SqliteEventStore.RestoreFromArchiveAsync(Options(whole, await SnapshotSinkAsync(sink))))
            .Should().BeTrue("precondition: the generation restores whole with its frames");
        using (var restoredWhole = Reopen(whole, keys))
        {
            var secondCreate = () => restoredWhole.Append(Event("""{"created":true}"""), expectedStreamVersion: 0);
            secondCreate.Should().Throw<ConcurrencyException>("precondition: the frames carry the stream's floor");
        }

        File.Delete(Path.Combine(sinkRoot, newest, FramesFileName));
        var target = NewTarget(root);

        var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(Options(target, sink));

        await restore.Should().ThrowAsync<IncompleteRestoreException>("the frames the manifest records were lost");
        File.Exists(target).Should().BeFalse("no database is placed, so no store opens there and accepts a second create of the stream");
    }

    [Theory]
    [InlineData(FrameExtent.OneFrameShort)]
    [InlineData(FrameExtent.AtTheManifest)]
    [InlineData(FrameExtent.OneFramePast)]
    public async Task R18_frames_one_frame_short_of_the_manifest_extent_refuse_and_frames_at_or_past_it_restore(FrameExtent extent)
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sinkRoot = Path.Combine(root.Path, "replica");
        var sink = new FileSystemReplicationSink(sinkRoot);
        var keys = new InMemoryKeyProvider();
        IReadOnlyList<EventEnvelope> archived;
        await using (var notifier = new EventNotifier())
        {
            using var store = await OpenAfterFirstBaseAsync(Options(Path.Combine(root.Path, "source.db"), sink), keys, notifier);
            var first = store.Append(Event("""{"extent":1}"""));
            for (var i = 2; i <= BaseEvents; i++)
                store.Append(Event($$"""{"extent":{{i}}}"""));
            // The last commit removes an event below the head, so its frames hold no event that sets the head: losing
            // them leaves the head where the manifest records it, and only the extent shows the loss.
            store.Maintenance.TruncateBelow(keepFromSequence: first.Sequence + 1, coveredThroughSequence: first.Sequence);
            archived = store.ReadFrom(0);
        }

        var newest = await DropClosingGenerationAsync(sink, sinkRoot);
        var framesFile = Path.Combine(sinkRoot, newest, FramesFileName);
        var frames = await File.ReadAllBytesAsync(framesFile);
        var manifest = await sink.ReadManifestAsync(newest);
        manifest!.CommittedWalBytes.Should().Be(frames.Length, "precondition: the manifest records the extent of the frames file");
        var frameBytes = WalFrameHeaderBytes + WalPageBytes(frames);
        switch (extent)
        {
            case FrameExtent.OneFrameShort:
                await File.WriteAllBytesAsync(framesFile, frames[..^frameBytes]);
                break;
            case FrameExtent.OneFramePast:
                // As a later ship leaves it when its frames landed and its manifest write did not.
                await sink.PutManifestAsync(newest, manifest with { CommittedWalBytes = frames.Length - frameBytes });
                break;
        }

        var target = NewTarget(root);

        var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(Options(target, sink));

        if (extent == FrameExtent.OneFrameShort)
        {
            var refusal = (await restore.Should().ThrowAsync<IncompleteRestoreException>("the frames fall one frame short of the manifest's extent")).Which;
            refusal.Message.Should().ContainAll("incomplete or stale", "write-ahead log", "Nothing was written");
            File.Exists(target).Should().BeFalse("a refused restore places no database at the target");
            return;
        }

        (await restore()).Should().BeTrue("the frames reach the manifest's extent");
        using var reopened = Reopen(target, keys);
        reopened.ReadFrom(0).Should().Equal(archived, "the restore holds every event the generation's frames carry");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(4152L)]
    public async Task R19_a_manifest_the_file_sink_writes_reads_back_equal(long? committedWalBytes)
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sink = new FileSystemReplicationSink(root.Path);
        var written = new ReplicationManifest { HeadSequence = 5, CommittedWalBytes = committedWalBytes };

        await sink.PutManifestAsync(GenerationId(1), written);

        (await sink.ReadManifestAsync(GenerationId(1))).Should().Be(written, "the sink reads back the manifest it wrote");
    }

    [Theory]
    [InlineData("5", 5L, null)]
    [InlineData("5 4152", 5L, 4152L)]
    public async Task R19_a_planted_manifest_text_of_one_or_two_plain_fields_reads_back(string text, long head, long? committedWalBytes)
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var generationFolder = Path.Combine(root.Path, GenerationId(1));
        Directory.CreateDirectory(generationFolder);
        await File.WriteAllTextAsync(Path.Combine(generationFolder, ManifestFileName), text);

        var read = await new FileSystemReplicationSink(root.Path).ReadManifestAsync(GenerationId(1));

        read.Should().Be(new ReplicationManifest { HeadSequence = head, CommittedWalBytes = committedWalBytes });
    }

    [Theory]
    [InlineData("5 x")]
    [InlineData("5  4152")]
    public async Task R19_a_manifest_whose_second_field_is_damaged_refuses_the_restore(string text)
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sinkRoot = Path.Combine(root.Path, "replica");
        var generation = await PlantGenerationAsync(sinkRoot, CheckpointedBase(BaseEvents).Bytes, text);
        var target = NewTarget(root);

        var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(Options(target, new FileSystemReplicationSink(sinkRoot)));

        var refusal = (await restore.Should().ThrowExactlyAsync<InvalidDataException>(
            $"the manifest of generation {generation} records a head and a second field that is not a whole number")).Which;
        refusal.Message.Should().Contain("damaged");
        EntriesOf(Path.GetDirectoryName(target)!).Should().BeEmpty("a refused restore places no database and no other file at the target");
    }

    [Fact]
    public async Task R21_a_byte_flipped_in_any_frame_of_a_truncated_generation_refuses_and_leaves_the_target_folder_empty()
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sinkRoot = Path.Combine(root.Path, "replica");
        var sink = new FileSystemReplicationSink(sinkRoot);
        await ArchiveAFullTruncationAsync(Path.Combine(root.Path, "source.db"), sink, new InMemoryKeyProvider());
        var newest = await DropClosingGenerationAsync(sink, sinkRoot);
        var framesFile = Path.Combine(sinkRoot, newest, FramesFileName);
        var frames = await File.ReadAllBytesAsync(framesFile);
        var pageBytes = WalPageBytes(frames);
        var frameBytes = WalFrameHeaderBytes + pageBytes;
        var frameCount = (frames.Length - WalHeaderBytes) / frameBytes;
        frameCount.Should().BeGreaterThan(0, "precondition: the generation's frames hold the truncation's commits");

        // Every frame in turn, one byte of its page flipped in place: the frames file keeps its length, so only where
        // SQLite's recovery stops shows the damage.
        for (var frame = 0; frame < frameCount; frame++)
        {
            var damaged = frames.ToArray();
            damaged[WalHeaderBytes + (frame * frameBytes) + WalFrameHeaderBytes + (pageBytes / 2)] ^= 0xFF;
            await File.WriteAllBytesAsync(framesFile, damaged);
            var folder = Path.Combine(root.Path, "target-" + frame.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(folder);
            var target = Path.Combine(folder, TargetName);

            var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(Options(target, sink));

            var refusal = (await restore.Should().ThrowAsync<IncompleteRestoreException>($"frame {frame} of {frameCount} is damaged")).Which;
            refusal.Message.Should().ContainAll("incomplete or stale", "Nothing was written");
            EntriesOf(folder).Should().BeEmpty($"a restore refused for frame {frame} leaves no database and no working file");
        }
    }

    [Fact]
    public async Task R22_frames_a_refused_batch_spilled_and_rolled_back_do_not_refuse_the_events_committed_around_them()
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sinkRoot = Path.Combine(root.Path, "replica");
        var fileSink = new FileSystemReplicationSink(sinkRoot);
        var keys = new InMemoryKeyProvider();
        const int committedFirst = 5;
        // Enough events of about 2 KB each that SQLite's page cache spills pages of the uncommitted batch into the -wal.
        const int batchEvents = 1200;
        var sink = new ManifestWatchingSink(fileSink, committedFirst);
        var source = Path.Combine(root.Path, "source.db");
        IReadOnlyList<EventEnvelope> acknowledged;
        await using (var notifier = new EventNotifier())
        {
            using var store = await OpenAfterFirstBaseAsync(Options(source, sink), keys, notifier);
            for (var i = 0; i < committedFirst; i++)
                store.Append(Event($$"""{"first":{{i}}}"""));
            // The pump has shipped the first events before the batch, so its next read of the -wal starts where they end.
            await sink.HeadShipped.WaitAsync(Waits.HangCeiling);
            var walBeforeBatch = new FileInfo(SqliteWal(source)).Length;

            var batch = new List<EventData>();
            for (var i = 0; i < batchEvents; i++)
            {
                var payload = $$"""{"blob":"{{Convert.ToBase64String(RandomNumberGenerator.GetBytes(1500))}}"}""";
                batch.Add(Event(payload) with { IdempotencyKey = "key-" + i.ToString(CultureInfo.InvariantCulture) });
            }

            batch.Add(Event("""{"duplicate":true}""") with { IdempotencyKey = "key-0" });
            var refusedBatch = () => store.Append(batch);
            refusedBatch.Should().Throw<InvalidOperationException>("precondition: the batch repeats an idempotency key, so it rolls back");
            new FileInfo(SqliteWal(source)).Length.Should().BeGreaterThan(walBeforeBatch, "precondition: the rolled-back batch spilled frames into the -wal");

            store.Append(Event("""{"after":true}"""));
            acknowledged = store.ReadFrom(0);
        }

        // The close ships the -wal to its end, the rolled-back frames included, and records that extent in the manifest.
        await DropClosingGenerationAsync(fileSink, sinkRoot);
        var target = NewTarget(root);

        (await SqliteEventStore.RestoreFromArchiveAsync(Options(target, fileSink)))
            .Should().BeTrue("the frames hold every commit, and the rolled-back frames after the last one hold none");

        using var reopened = Reopen(target, keys);
        reopened.ReadFrom(0).Should().Equal(acknowledged, "the restore holds every acknowledged event");
    }

    [Theory]
    [InlineData("4 272", false)]
    [InlineData("4 152473", false)]
    [InlineData("4 ", false)]
    [InlineData("4 0", true)]
    public async Task R23_a_manifest_extent_no_log_can_hold_or_an_empty_second_field_refuses_as_damage(string text, bool restores)
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sinkRoot = Path.Combine(root.Path, "replica");
        // A base of four events, the head every planted text records; it carries no frames.
        var archived = CheckpointedBase(4);
        await PlantGenerationAsync(sinkRoot, archived.Bytes, text);
        var target = NewTarget(root);

        var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(Options(target, new FileSystemReplicationSink(sinkRoot)));

        if (restores)
        {
            (await restore()).Should().BeTrue("a recorded extent of 0 bytes is one an empty log holds");
            ReadUnkeyed(target).Should().Equal(archived.Events, "the restore holds the base's events");
            return;
        }

        var refusal = (await restore.Should().ThrowExactlyAsync<InvalidDataException>($"the manifest '{text}' is damaged")).Which;
        refusal.Message.Should().Contain("damaged");
        EntriesOf(Path.GetDirectoryName(target)!).Should().BeEmpty("a refused restore places no database and no other file at the target");
    }

    [Theory]
    [InlineData(EarlyRefusal.JournalModeDelete)]
    [InlineData(EarlyRefusal.ReadOnly)]
    [InlineData(EarlyRefusal.FileUri)]
    [InlineData(EarlyRefusal.NoKey)]
    public async Task R24_a_restore_refused_for_its_options_does_not_create_the_target_folder(EarlyRefusal refusal)
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sink = await OneGenerationArchiveAsync(CheckpointedBase(BaseEvents).Bytes, BaseEvents);
        var folder = Path.Combine(root.Path, "never");
        var target = Path.Combine(folder, TargetName);
        var (options, refusedWith) = refusal switch
        {
            EarlyRefusal.JournalModeDelete => (
                new SqliteDatabaseOptions { DataSource = target, Password = Password, Pooling = false, ReplicationSink = sink, JournalMode = SqliteJournalMode.Delete },
                typeof(InvalidOperationException)),
            EarlyRefusal.ReadOnly => (
                new SqliteDatabaseOptions { DataSource = target, Password = Password, Pooling = false, ReplicationSink = sink, ReadOnly = true },
                typeof(StoreReadOnlyException)),
            EarlyRefusal.FileUri => (
                new SqliteDatabaseOptions { DataSource = new Uri(target).AbsoluteUri, Password = Password, Pooling = false, ReplicationSink = sink },
                typeof(ArgumentException)),
            _ => (
                new SqliteDatabaseOptions { DataSource = target, Pooling = false, ReplicationSink = sink },
                typeof(InvalidOperationException)),
        };

        var thrown = await Record.ExceptionAsync(async () => await SqliteEventStore.RestoreFromArchiveAsync(options));

        thrown.Should().BeAssignableTo(refusedWith, "the restore refuses these options");
        Directory.Exists(folder).Should().BeFalse("options refused before anything is written leave no folder behind");
    }

    [SkippableFact]
    public async Task R25_a_restored_copy_a_hook_connection_holds_open_is_named_in_the_refusal()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), WindowsOnly);
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sinkRoot = Path.Combine(root.Path, "replica");
        var sink = new FileSystemReplicationSink(sinkRoot);
        await ReplicateAsync(Path.Combine(root.Path, "source.db"), sink, new InMemoryKeyProvider(), eventCount: 3);
        await DropClosingGenerationAsync(sink, sinkRoot);
        var target = NewTarget(root);

        string? held = null;
        SqliteConnection? reader = null;
        SqliteTransaction? heldRead = null;
        var options = new SqliteDatabaseOptions
        {
            DataSource = target,
            Password = Password,
            Pooling = false,
            ReplicationSink = sink,
            BusyTimeoutMs = 0,
            // On the first open of a file other than the target, a second connection to that same file starts a read
            // and keeps it open past the restore, as a hook that holds its own connection would.
            OnConnectionOpened = connection =>
            {
                if (reader is not null || Path.GetFileName(connection.DataSource) == TargetName)
                    return;
                held = connection.DataSource;
                reader = new SqliteConnectionFactory(Options(held)).Open();
                heldRead = reader.BeginTransaction(deferred: true);
                using var read = reader.CreateCommand();
                read.Transaction = heldRead;
                read.CommandText = "SELECT COUNT(*) FROM sqlite_master;";
                read.ExecuteScalar();
            },
        };

        try
        {
            var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(options);

            var refusal = (await restore.Should().ThrowExactlyAsync<InvalidOperationException>(
                "the held read keeps the restored copy's frames from being folded into one file")).Which;
            held.Should().NotBeNull("precondition: the hook held a connection to the restored copy");
            File.Exists(held).Should().BeTrue("precondition: on Windows the open connection keeps the restored copy from being deleted");
            refusal.Message.Should().ContainAll(Path.GetFileName(held!), "could not fold", "Nothing was written");
        }
        finally
        {
            heldRead?.Dispose();
            reader?.Dispose();
        }
    }

    [SkippableFact]
    public async Task R26_a_sink_whose_base_path_is_longer_than_max_path_ships_and_restores_every_event()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), WindowsOnlyLongPath);
        using var root = new TempDirectory("metatron-atomic-", create: true);
        // Only the sink's folder is long: SQLite cannot open a database path that long, so the store and the target keep
        // short paths, and only the sink's own renames meet the long path.
        var sinkRoot = Path.Combine(root.Path, "replica");
        for (var level = 0; sinkRoot.Length <= WindowsMaxPath; level++)
            sinkRoot = Path.Combine(sinkRoot, "nested-folder-" + level.ToString(CultureInfo.InvariantCulture) + new string('x', 40));
        var sink = new FileSystemReplicationSink(sinkRoot);
        var keys = new InMemoryKeyProvider();

        var archived = await ReplicateAsync(Path.Combine(root.Path, "source.db"), sink, keys, eventCount: 3);
        var newest = await DropClosingGenerationAsync(sink, sinkRoot);
        Path.GetFullPath(Path.Combine(sinkRoot, newest, BaseFileName)).Length
            .Should().BeGreaterThan(WindowsMaxPath, "precondition: the base's full path is longer than MAX_PATH");
        File.Exists(Path.Combine(sinkRoot, newest, FramesFileName)).Should().BeTrue("precondition: the generation carries frames");
        var target = NewTarget(root);

        (await SqliteEventStore.RestoreFromArchiveAsync(Options(target, sink))).Should().BeTrue("the sink holds a whole generation");

        using var reopened = Reopen(target, keys);
        reopened.ReadFrom(0).Should().Equal(archived, "the restore holds every event shipped under the long path");
    }

    [Fact]
    public async Task R27_a_generation_of_64_KiB_pages_restores_every_event()
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sinkRoot = Path.Combine(root.Path, "replica");
        var sink = new FileSystemReplicationSink(sinkRoot);
        var keys = new InMemoryKeyProvider();
        var source = Path.Combine(root.Path, "source.db");
        // The page size is fixed before the first page is written: an empty file, keyed with the store's password, takes
        // SQLite's largest page size and WAL mode, and the table made and dropped writes its first pages at that size.
        var connectionString = new SqliteConnectionStringBuilder { DataSource = source, Password = Password, Pooling = false }.ToString();
        using (var connection = new SqliteConnection(connectionString))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = string.Create(
                CultureInfo.InvariantCulture,
                $"PRAGMA page_size={LargestPageBytes}; PRAGMA journal_mode=WAL; CREATE TABLE probe(a); DROP TABLE probe;");
            command.ExecuteNonQuery();
        }

        var archived = await ReplicateAsync(source, sink, keys, eventCount: 5);
        var newest = await DropClosingGenerationAsync(sink, sinkRoot);
        WalPageBytes(await sink.ReadFramesAsync(newest)).Should().Be(LargestPageBytes, "precondition: the generation's frames carry 64 KiB pages");
        var target = NewTarget(root);

        (await SqliteEventStore.RestoreFromArchiveAsync(Options(target, sink))).Should().BeTrue("the generation's frames are whole");

        using var reopened = Reopen(target, keys);
        reopened.ReadFrom(0).Should().Equal(archived, "the restore holds every event the 64 KiB frames carry");
    }

    [Fact]
    public async Task R28_a_manifest_whose_head_is_not_a_number_refuses_when_it_records_bytes_and_reads_as_absent_alone()
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var damagedRoot = Path.Combine(root.Path, "damaged");
        await PlantGenerationAsync(damagedRoot, CheckpointedBase(BaseEvents).Bytes, "x 4152");
        var aloneRoot = Path.Combine(root.Path, "alone");
        await PlantGenerationAsync(aloneRoot, CheckpointedBase(BaseEvents).Bytes, "x");
        var target = NewTarget(root);

        var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(Options(target, new FileSystemReplicationSink(damagedRoot)));

        var refusal = (await restore.Should().ThrowExactlyAsync<InvalidDataException>(
            "a manifest that records write-ahead log bytes after a head that is not a number is damaged")).Which;
        refusal.Message.Should().ContainAll("damaged", "x", "4152");
        EntriesOf(Path.GetDirectoryName(target)!).Should().BeEmpty("a refused restore places no database and no other file at the target");
        (await new FileSystemReplicationSink(aloneRoot).ReadManifestAsync(GenerationId(1)))
            .Should().BeNull("one field that is not a number reads as no manifest, as an earlier version read it");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task R20_a_one_field_manifest_an_older_version_wrote_still_guards_the_restore(int manifestAboveHead)
    {
        using var root = new TempDirectory("metatron-atomic-", create: true);
        var sinkRoot = Path.Combine(root.Path, "replica");
        var sink = new FileSystemReplicationSink(sinkRoot);
        var archived = CheckpointedBase(BaseEvents);
        var generation = GenerationId(1);
        await sink.PutBaseAsync(generation, new MemoryStream(archived.Bytes));
        var manifestHead = BaseEvents + manifestAboveHead;
        await File.WriteAllTextAsync(
            Path.Combine(sinkRoot, generation, ManifestFileName), manifestHead.ToString(CultureInfo.InvariantCulture));
        var target = NewTarget(root);

        var restore = async () => await SqliteEventStore.RestoreFromArchiveAsync(Options(target, sink));

        if (manifestAboveHead > 0)
        {
            await restore.Should().ThrowAsync<IncompleteRestoreException>("the restored head is one below the manifest head");
            File.Exists(target).Should().BeFalse("a refused restore places no database at the target");
            return;
        }

        (await restore()).Should().BeTrue("the restored head meets the one-field manifest");
        ReadUnkeyed(target).Should().Equal(archived.Events, "the restore holds the base's events");
    }

    private static string GenerationId(long number) => number.ToString("D20", CultureInfo.InvariantCulture);

    // The restore target inside a folder of its own, which exists and is empty.
    private static string NewTarget(TempDirectory root)
    {
        var folder = Path.Combine(root.Path, "target");
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, TargetName);
    }

    private static string SqliteWal(string databaseFile) => databaseFile + "-wal";

    // The names in a folder, in ordinal order; none for a folder that does not exist.
    private static string[] EntriesOf(string folder) =>
        Directory.Exists(folder)
            ? [.. Directory.GetFileSystemEntries(folder).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal)]
            : [];

    private static string? Sha256OrAbsent(string path) =>
        File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : null;

    // The target's database, its SQLite sidecars, and the staging names an earlier version's restore used.
    private static void ShouldHoldNoDatabaseFiles(string target, string because)
    {
        string[] names =
        [
            target, SqliteWal(target), target + "-shm", target + "-journal",
            target + LegacyStagingSuffix, SqliteWal(target) + LegacyStagingSuffix,
        ];
        names.Where(File.Exists).Should().BeEmpty(because);
    }

    // Opens an encrypted store at `dbFile` that replicates to `sink`, appends `eventCount` events and closes it. The close
    // ships the last frames and the manifest, checkpoints, and ships one more generation whose base holds every event.
    private static async Task<IReadOnlyList<EventEnvelope>> ReplicateAsync(
        string dbFile, IDurableReplicationSink sink, IKeyProvider keys, int eventCount)
    {
        await using var notifier = new EventNotifier();
        using var store = await OpenAfterFirstBaseAsync(Options(dbFile, sink), keys, notifier);
        for (var i = 0; i < eventCount; i++)
            store.Append(Event($$"""{"archived":{{i}}}"""));
        return store.ReadFrom(0);
    }

    // Deletes the generation a replicating store's close shipped last, which holds a base alone. The archive is then as a
    // crash before that close's checkpoint leaves it: its newest generation is a base with frames and a manifest. Returns
    // that generation.
    private static async Task<string> DropClosingGenerationAsync(FileSystemReplicationSink sink, string sinkRoot)
    {
        var generations = await sink.ListGenerationsAsync();
        Directory.Delete(Path.Combine(sinkRoot, generations[^1]), recursive: true);
        return generations[^2];
    }

    // Options for a file keyed with `password` instead of the fixture's.
    private static SqliteDatabaseOptions PasswordOptions(string dataSource, string password) =>
        new() { DataSource = dataSource, Password = password, Pooling = false };

    // A value for `property` other than the one `fresh` holds. A delegate is a new instance that returns its type's
    // default; a property of a type this does not know fails the fact, so a new kind of setting is given a value here.
    private static object NonDefaultValue(PropertyInfo property, SqliteDatabaseOptions fresh)
    {
        var type = property.PropertyType;
        var current = property.GetValue(fresh);
        if (typeof(Delegate).IsAssignableFrom(type))
        {
            var invoke = type.GetMethod(nameof(Action.Invoke))!;
            var parameters = invoke.GetParameters().Select(p => Expression.Parameter(p.ParameterType)).ToArray();
            return Expression.Lambda(type, Expression.Default(invoke.ReturnType), parameters).Compile();
        }

        var valueType = Nullable.GetUnderlyingType(type) ?? type;
        return valueType switch
        {
            _ when valueType == typeof(string) => property.Name + "-value",
            _ when valueType == typeof(bool) => !(bool)current!,
            _ when valueType == typeof(int) => (int)current! + 7,
            _ when valueType == typeof(long) => (current is long number ? number : 0) + 7,
            _ when valueType == typeof(ReadOnlyMemory<byte>) => new ReadOnlyMemory<byte>(new byte[32]),
            _ when valueType.IsEnum => Enum.GetValues(valueType).Cast<object>().First(v => !v.Equals(current)),
            _ when valueType == typeof(ILogSink) => new InMemoryLogSink(),
            _ when valueType == typeof(IDurableReplicationSink) => new InMemoryReplicationSink(),
            _ => throw new InvalidOperationException($"R12 has no value for {property.Name} of type {type}: add one."),
        };
    }

    // The page size a write-ahead log's header records (bytes 8 to 11, big-endian).
    private static int WalPageBytes(byte[] wal) => (int)BinaryPrimitives.ReadUInt32BigEndian(wal.AsSpan(8, 4));

    // Writes a FileSystemReplicationSink generation under `sinkRoot` by hand: `baseBytes` as its base, `manifestText` as
    // its manifest file, and no frames. Returns the generation.
    private static async Task<string> PlantGenerationAsync(string sinkRoot, byte[] baseBytes, string manifestText)
    {
        var generation = GenerationId(1);
        await new FileSystemReplicationSink(sinkRoot).PutBaseAsync(generation, new MemoryStream(baseBytes));
        await File.WriteAllTextAsync(Path.Combine(sinkRoot, generation, ManifestFileName), manifestText);
        return generation;
    }

    // A replicating store at `dbFile` appends one event and then truncates the log through it, so the stream's only record
    // is its floor, written in the frames; its close ships them.
    private static async Task ArchiveAFullTruncationAsync(string dbFile, IDurableReplicationSink sink, IKeyProvider keys)
    {
        await using var notifier = new EventNotifier();
        using var store = await OpenAfterFirstBaseAsync(Options(dbFile, sink), keys, notifier);
        var created = store.Append(Event("""{"created":true}"""));
        store.Maintenance.TruncateBelow(keepFromSequence: created.Sequence + 1, coveredThroughSequence: created.Sequence);
    }

    // Writes an encrypted store with `eventCount` events at `dbFile` and closes it.
    private static void CloseStoreWithEvents(string dbFile, string label, int eventCount)
    {
        using var store = Open(Options(dbFile), new InMemoryKeyProvider(), notifier: null);
        for (var i = 0; i < eventCount; i++)
            store.Append(Event($$"""{"{{label}}":{{i}}}"""));
    }

    // Copies the database and -wal of a store at `storeFile` to `target` while the store is open and its last appends
    // are still in its -wal, as a crash of that store leaves them. Returns the events the store held.
    private static IReadOnlyList<EventEnvelope> CopyOpenStoreFiles(string storeFile, string target, IKeyProvider keys, int eventCount)
    {
        using var store = Open(Options(storeFile), keys, notifier: null);
        for (var i = 0; i < eventCount; i++)
            store.Append(Event($$"""{"other":{{i}}}"""));
        LockFreeCopy.Copy(storeFile, target);
        LockFreeCopy.Copy(SqliteWal(storeFile), SqliteWal(target));
        return store.ReadFrom(0);
    }

    // A database whose file alone holds `events` events: Reclaim folds the -wal into it (VACUUM and
    // wal_checkpoint(TRUNCATE)), which a store without a sink allows. Returns its bytes and the events it holds.
    private static (byte[] Bytes, IReadOnlyList<EventEnvelope> Events) CheckpointedBase(int events)
    {
        using var file = new TempDbPath();
        IReadOnlyList<EventEnvelope> written;
        using (var store = new SqliteEventStore(
            new SqliteConnectionFactory(Options(file.DbFile)), new ManualClock(Origin), new MonotonicIdGenerator()))
        {
            for (var i = 1; i <= events; i++)
                store.Append(Event($$"""{"base":{{i}}}"""));
            store.Maintenance.Reclaim();
            written = store.ReadFrom(0);
        }

        return (File.ReadAllBytes(file.DbFile), written);
    }

    // An archive of one generation: `baseBytes` as its base, no frames, and a manifest when `manifestHead` is given.
    private static async Task<InMemoryReplicationSink> OneGenerationArchiveAsync(byte[] baseBytes, long? manifestHead)
    {
        var sink = new InMemoryReplicationSink();
        var generation = GenerationId(1);
        await sink.PutBaseAsync(generation, new MemoryStream(baseBytes));
        if (manifestHead is { } head)
            await sink.PutManifestAsync(generation, new ReplicationManifest { HeadSequence = head });
        return sink;
    }

    // The events of a restored database that CheckpointedBase wrote, which has no chain or payload keys.
    private static IReadOnlyList<EventEnvelope> ReadUnkeyed(string dbFile)
    {
        using var store = new SqliteEventStore(
            new SqliteConnectionFactory(Options(dbFile)), new ManualClock(Origin), new MonotonicIdGenerator());
        return store.ReadFrom(0);
    }

    // A snapshot stream that delivers `delivered` and then fails with Failure where a whole stream would end.
    private sealed class CutOffStream(ReadOnlyMemory<byte> delivered, IOException? failure = null) : Stream
    {
        private int _position;

        public IOException Failure { get; } = failure ?? new IOException("The snapshot stream was cut off.");

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_position == delivered.Length)
                throw Failure;
            var count = Math.Min(buffer.Length, delivered.Length - _position);
            delivered.Span.Slice(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer.AsSpan(offset, count)));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // A base stream that cancels `cancel` at its first read and otherwise reads `inner`.
    private sealed class CancelOnFirstReadStream(Stream inner, CancellationTokenSource cancel) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            cancel.Cancel();
            return inner.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancel.Cancel();
            return inner.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }
    }

    // A sink whose base stream, frames read or manifest read fails with `failure`, as `fault` names.
    private sealed class FailingSink(IDurableReplicationSink inner, RestoreFault fault, IOException failure)
        : DelegatingReplicationSink(inner)
    {
        public override async Task<Stream?> OpenBaseAsync(string generation, CancellationToken cancellationToken = default)
        {
            var stream = await base.OpenBaseAsync(generation, cancellationToken);
            if (fault != RestoreFault.BaseStreamCutOff || stream is null)
                return stream;

            using var whole = new MemoryStream();
            await using (stream)
                await stream.CopyToAsync(whole, cancellationToken);
            return new CutOffStream(whole.ToArray().AsMemory(0, (int)(whole.Length / 2)), failure);
        }

        public override Task<byte[]> ReadFramesAsync(string generation, CancellationToken cancellationToken = default) =>
            fault == RestoreFault.FramesReadFails
                ? Task.FromException<byte[]>(failure)
                : base.ReadFramesAsync(generation, cancellationToken);

        public override Task<ReplicationManifest?> ReadManifestAsync(string generation, CancellationToken cancellationToken = default) =>
            fault == RestoreFault.ManifestReadFails
                ? Task.FromException<ReplicationManifest?>(failure)
                : base.ReadManifestAsync(generation, cancellationToken);
    }

    // A sink whose HeadShipped completes once a manifest at or above `head` is recorded: the pump has shipped the events
    // through `head`.
    private sealed class ManifestWatchingSink(IDurableReplicationSink inner, long head) : DelegatingReplicationSink(inner)
    {
        private readonly TaskCompletionSource _headShipped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task HeadShipped => _headShipped.Task;

        public override async Task PutManifestAsync(string generation, ReplicationManifest manifest, CancellationToken cancellationToken = default)
        {
            await base.PutManifestAsync(generation, manifest, cancellationToken);
            if (manifest.HeadSequence >= head)
                _headShipped.TrySetResult();
        }
    }

    // A sink whose base stream cancels `cancel` at its first read.
    private sealed class CancellingSink(IDurableReplicationSink inner, CancellationTokenSource cancel) : DelegatingReplicationSink(inner)
    {
        public override async Task<Stream?> OpenBaseAsync(string generation, CancellationToken cancellationToken = default) =>
            await base.OpenBaseAsync(generation, cancellationToken) is { } stream ? new CancelOnFirstReadStream(stream, cancel) : null;
    }
}
