using System.Globalization;
using System.Runtime.InteropServices;
using Metatron.Snapshots;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// A re-key owns the names it deletes or creates beside its target: a source that is one of those files is refused
/// with nothing changed, and a name whose file identity cannot be read is refused too. A distinct target that already
/// exists is a completed re-key only when it matches the source, its sequence high-water and its stream versions
/// included; a sidecar whose file entry cannot be read is refused, never read as absent. Each fact drives
/// <see cref="SqliteEventStore.RekeyAsync"/> on files in its own temp folder; a link fact skips where this account may
/// not create a link.
/// </summary>
public sealed class RekeyOwnNamesAndCompletedTargetTests
{
    private const string OldPassword = "own-names-old-password";
    private const string NewPassword = "own-names-new-password";

    // The events each seeded ledger holds (N).
    private const int LedgerEvents = 3;

    // The file name every fact gives the target.
    private const string LedgerName = "ledger.db";

    // The stream every seeded ledger appends to, and the projection its snapshot is saved for.
    private const string StreamId = "s";
    private const string Projection = "p";

    // The re-key's working files beside a database file, as LedgerRekeyTests spells them.
    private const string PartialSuffix = ".rekey.partial";
    private const string LockSuffix = ".rekey.lock";
    private const string StaleBackupSuffix = ".rekey.bak";

    private const string CannotCreateSymbolicLink =
        "Windows lets only an administrator, or a user in Developer Mode, create a symbolic link; every other platform runs this.";

    private static readonly DateTimeOffset Origin = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(StaleBackupSuffix)]
    [InlineData(PartialSuffix)]
    [InlineData(PartialSuffix + SqliteSidecar.WalSuffix)]
    [InlineData(PartialSuffix + SqliteSidecar.SharedMemorySuffix)]
    [InlineData(PartialSuffix + SqliteSidecar.RollbackJournalSuffix)]
    [InlineData(LockSuffix)]
    [InlineData(SqliteSidecar.WalSuffix)]
    [InlineData(SqliteSidecar.SharedMemorySuffix)]
    [InlineData(SqliteSidecar.RollbackJournalSuffix)]
    public async Task R01_a_source_named_as_one_of_the_targets_working_files_is_refused_and_keeps_its_events(string suffix)
    {
        using var folder = new TempDirectory("metatron-rekey-own-", create: true);
        var target = Path.Combine(folder.Path, LedgerName);
        var source = target + suffix;
        SeedLedger(source);

        var rekey = () => RekeyAsync(Request(source, target));

        (await rekey.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain(Path.GetFileName(source)).And.Contain("same file").And.Contain("Nothing was changed");
        EventCountUnder(source, OldPassword).Should().Be(LedgerEvents, "a refused re-key leaves every event of the source");
        File.Exists(target).Should().BeFalse("a refused re-key makes no target");
    }

    [SkippableFact]
    public async Task R02_a_source_that_is_a_link_to_the_targets_stale_backup_name_is_refused_and_the_backup_keeps_its_events()
    {
        using var folder = new TempDirectory("metatron-rekey-own-", create: true);
        var target = Path.Combine(folder.Path, LedgerName);
        var backup = target + StaleBackupSuffix;
        SeedLedger(backup);
        var link = Path.Combine(folder.Path, "source-link.db");
        Skip.IfNot(TryCreateSymbolicLink(link, backup), CannotCreateSymbolicLink);

        var rekey = () => RekeyAsync(Request(link, target));

        (await rekey.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain(Path.GetFileName(backup)).And.Contain("same file").And.Contain("Nothing was changed");
        EventCountUnder(backup, OldPassword).Should().Be(LedgerEvents, "a refused re-key leaves every event of the file the link leads to");
    }

    [SkippableFact]
    public async Task R03_a_source_at_the_backup_name_beside_a_linked_target_is_refused_and_both_ledgers_stay_as_they_were()
    {
        using var folder = new TempDirectory("metatron-rekey-own-", create: true);
        var real = Path.Combine(folder.Path, "real.db");
        SeedLedger(real);
        var link = Path.Combine(folder.Path, "link.db");
        Skip.IfNot(TryCreateSymbolicLink(link, real), CannotCreateSymbolicLink);

        // The stale backup beside the target as spelled, the name a build that did not resolve links gave it.
        var source = link + StaleBackupSuffix;
        SeedLedger(source);
        var realBefore = await File.ReadAllBytesAsync(real);

        var rekey = () => RekeyAsync(Request(source, link));

        (await rekey.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain(Path.GetFileName(source)).And.Contain("same file").And.Contain("Nothing was changed");
        EventCountUnder(source, OldPassword).Should().Be(LedgerEvents, "a refused re-key leaves every event of the source");
        (await File.ReadAllBytesAsync(real)).Should().Equal(realBefore, "a refused re-key leaves the ledger the link leads to");
    }

    [Fact]
    public async Task R04_a_stale_backup_whose_file_identity_cannot_be_read_is_refused_and_kept()
    {
        using var folder = new TempDirectory("metatron-rekey-own-", create: true);
        var target = Path.Combine(folder.Path, LedgerName);
        var source = Path.Combine(folder.Path, "source.db");
        SeedLedger(source);
        var stale = target + StaleBackupSuffix;
        const string staleText = "left by an interrupted re-key";
        await File.WriteAllTextAsync(stale, staleText);

        var rekey = () => RekeyAsync(Request(source, target, readEntry: Override(stale, FileEntry.Unreadable)));

        (await rekey.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain(Path.GetFileName(stale)).And.Contain("cannot tell whether").And.Contain("Nothing was changed");
        (await File.ReadAllTextAsync(stale)).Should().Be(staleText, "a refused re-key deletes no file it could not compare");
        EventCountUnder(source, OldPassword).Should().Be(LedgerEvents, "a refused re-key leaves every event of the source");
        File.Exists(target).Should().BeFalse("a refused re-key makes no target");
    }

    [Fact]
    public async Task R05_a_readable_stale_backup_that_is_not_the_source_is_swept()
    {
        using var folder = new TempDirectory("metatron-rekey-own-", create: true);
        var target = Path.Combine(folder.Path, LedgerName);
        var source = Path.Combine(folder.Path, "source.db");
        SeedLedger(source);
        var stale = target + StaleBackupSuffix;
        await File.WriteAllTextAsync(stale, "left by an interrupted re-key");

        var result = await RekeyAsync(Request(source, target));

        result.Performed.Should().BeTrue();
        File.Exists(stale).Should().BeFalse("a stale backup that is another file than the source is swept");
    }

    [Fact]
    public async Task R06_a_missing_source_spelled_as_the_targets_partial_is_reported_as_missing()
    {
        using var folder = new TempDirectory("metatron-rekey-own-", create: true);
        var target = Path.Combine(folder.Path, LedgerName);
        var source = target + PartialSuffix;

        var rekey = () => RekeyAsync(Request(source, target));

        (await rekey.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain("does not exist").And.NotContain("same file").And.NotContain("cannot tell whether").And.NotContain("symbolic link");
    }

    [Fact]
    public async Task R07_a_truncated_source_refuses_an_empty_target_as_differing_in_its_sequence_high_water()
    {
        using var folder = new TempDirectory("metatron-rekey-own-", create: true);
        var source = Path.Combine(folder.Path, "source.db");
        var target = Path.Combine(folder.Path, LedgerName);
        AppendThenTruncateAll(source, OldPassword, LedgerEvents);
        OpenLedger(target, NewPassword).Dispose();
        var highWaterBefore = SequenceHighWater(source, OldPassword);

        var rekey = () => RekeyAsync(Request(source, target));

        (await rekey.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain("is not a completed re-key of THIS").And.Contain("sequence high-water").And.NotContain("may not open it");
        SequenceHighWater(source, OldPassword).Should().Be(highWaterBefore, "a refused re-key leaves the source's high-water");
        using var reopened = OpenLedger(source, OldPassword);
        new SqliteSnapshotStore(reopened).TryLoadLatest(Projection).Should().NotBeNull("a refused re-key leaves the source's snapshot");
    }

    [Fact]
    public async Task R08_a_completed_rekey_of_a_truncated_source_is_a_no_op_when_run_again()
    {
        using var folder = new TempDirectory("metatron-rekey-own-", create: true);
        var source = Path.Combine(folder.Path, "source.db");
        var target = Path.Combine(folder.Path, LedgerName);
        AppendThenTruncateAll(source, OldPassword, LedgerEvents);

        (await RekeyAsync(Request(source, target))).Performed.Should().BeTrue("the first run builds the target");

        (await RekeyAsync(Request(source, target))).Performed.Should().BeFalse("the target is a completed re-key of this source");
    }

    [Fact]
    public async Task R09_a_completed_rekey_of_a_never_appended_source_is_a_no_op_when_run_again()
    {
        using var folder = new TempDirectory("metatron-rekey-own-", create: true);
        var source = Path.Combine(folder.Path, "source.db");
        var target = Path.Combine(folder.Path, LedgerName);
        OpenLedger(source, OldPassword).Dispose();

        (await RekeyAsync(Request(source, target))).Performed.Should().BeTrue("the first run builds the target");

        (await RekeyAsync(Request(source, target))).Performed.Should().BeFalse("the target is a completed re-key of this source");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task R10_a_truncated_target_is_a_completed_rekey_only_at_the_sources_sequence_high_water(int targetEventsBeyondSource)
    {
        using var folder = new TempDirectory("metatron-rekey-own-", create: true);
        var source = Path.Combine(folder.Path, "source.db");
        var target = Path.Combine(folder.Path, LedgerName);
        AppendThenTruncateAll(source, OldPassword, LedgerEvents);
        AppendThenTruncateAll(target, NewPassword, LedgerEvents + targetEventsBeyondSource);

        var rekey = () => RekeyAsync(Request(source, target));

        if (targetEventsBeyondSource == 0)
        {
            (await rekey()).Performed.Should().BeFalse("the target holds what the source holds: no event, at the source's high-water");
        }
        else
        {
            (await rekey.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message.Should()
                .Contain("is not a completed re-key of THIS").And.Contain("sequence high-water");
        }
    }

    [Fact]
    public async Task R11_a_held_lock_beside_the_target_refuses_an_in_place_rekey_as_already_in_progress()
    {
        using var folder = new TempDirectory("metatron-rekey-own-", create: true);
        var ledger = Path.Combine(folder.Path, LedgerName);
        SeedLedger(ledger);
        using var held = new FileStream(
            Path.GetFullPath(ledger) + LockSuffix, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

        var rekey = () => RekeyAsync(Request(ledger, ledger));

        (await rekey.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message.Should().Contain("already in progress");
    }

    [Fact]
    public async Task R12_a_source_appended_and_truncated_after_its_rekey_refuses_the_rerun_and_leaves_the_target()
    {
        using var folder = new TempDirectory("metatron-rekey-own-", create: true);
        var source = Path.Combine(folder.Path, "source.db");
        var target = Path.Combine(folder.Path, LedgerName);
        OpenLedger(source, OldPassword).Dispose();
        (await RekeyAsync(Request(source, target))).Performed.Should().BeTrue("the first run builds the target from the empty source");

        using (var store = OpenLedger(source, OldPassword))
        {
            var appended = store.Append(Event(1), expectedStreamVersion: 0);
            SaveSnapshotThrough(store, appended.Sequence);
            store.Maintenance.TruncateBelow(keepFromSequence: appended.Sequence + 1, coveredThroughSequence: appended.Sequence);
        }

        // The target as a consumer leaves it once opened, so the bytes compared below change only if the re-key writes.
        OpenLedger(target, NewPassword).Dispose();
        var targetBefore = await File.ReadAllBytesAsync(target);

        var rekey = () => RekeyAsync(Request(source, target));

        (await rekey.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain("is not a completed re-key of THIS");
        (await File.ReadAllBytesAsync(target)).Should().Equal(targetBefore, "a refused re-key leaves the existing target");
    }

    [Fact]
    public async Task R13_a_target_that_differs_from_the_source_only_in_a_stream_floor_is_refused_as_differing_in_stream_versions()
    {
        using var folder = new TempDirectory("metatron-rekey-own-", create: true);
        var source = Path.Combine(folder.Path, "source.db");
        var target = Path.Combine(folder.Path, LedgerName);
        using (var store = OpenLedger(source, OldPassword))
        {
            var a = store.Append(Event(1, streamId: "a"));
            var b = store.Append(Event(1, streamId: "b"));
            SaveSnapshotThrough(store, a.Sequence);

            // Stream "a" loses its one event and keeps its version as a floor; stream "b" keeps its event.
            store.Maintenance.TruncateBelow(keepFromSequence: b.Sequence, coveredThroughSequence: a.Sequence);
        }

        (await RekeyAsync(Request(source, target))).Performed.Should().BeTrue("the first run builds the target");
        SqliteRaw.Exec(Factory(target, NewPassword), "DELETE FROM stream_floors;");

        var rekey = () => RekeyAsync(Request(source, target));

        (await rekey.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain("is not a completed re-key of THIS").And.Contain("stream versions").And.NotContain("sequence high-water");
    }

    [SkippableFact]
    [Trait("Platform", "Windows")]
    public async Task R14_a_source_named_as_the_lock_in_another_case_is_refused_where_the_temp_folder_folds_case()
    {
        // Runs where the temp folder's filesystem folds case: NTFS on Windows, and APFS as macOS formats it by default.
        Skip.IfNot(FileIdentityTests.TempDirectoryIsCaseInsensitive(), "needs a case-insensitive filesystem for the temp directory");
        using var folder = new TempDirectory("metatron-rekey-own-", create: true);
        var target = Path.Combine(folder.Path, LedgerName);
        var source = target + LockSuffix.ToUpperInvariant();
        SeedLedger(source);

        var rekey = () => RekeyAsync(Request(source, target));

        // The working name is the lock as the re-key spells it, which the source's spelling does not contain.
        (await rekey.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain(LedgerName + LockSuffix).And.Contain("same file").And.Contain("Nothing was changed");
        EventCountUnder(source, OldPassword).Should().Be(
            LedgerEvents, "a refused re-key leaves every event of the source on {0}", RuntimeInformation.OSDescription);
        File.Exists(target).Should().BeFalse("a refused re-key makes no target");
    }

    [Fact]
    public async Task R15_an_in_place_rekey_refuses_a_wal_whose_file_entry_cannot_be_read()
    {
        using var folder = new TempDirectory("metatron-rekey-own-", create: true);
        var ledger = Path.Combine(folder.Path, LedgerName);
        SeedLedger(ledger);
        var wal = SqliteSidecar.WalPath(ledger);

        var rekey = () => RekeyAsync(Request(ledger, ledger, readEntry: Override(wal, FileEntry.Unreadable)));

        (await rekey.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain(Path.GetFileName(wal)).And.Contain("cannot read the file entry").And.Contain("Nothing was changed");
        EventCountUnder(ledger, OldPassword).Should().Be(LedgerEvents, "a refused re-key leaves the ledger under the old password");
    }

    [Fact]
    public async Task R16_a_target_wal_whose_identity_cannot_be_read_is_refused_with_a_clean_close_remedy_and_kept()
    {
        using var folder = new TempDirectory("metatron-rekey-own-", create: true);
        var source = Path.Combine(folder.Path, "source.db");
        var target = Path.Combine(folder.Path, LedgerName);
        SeedLedger(source);
        OpenLedger(target, NewPassword).Dispose();
        var wal = SqliteSidecar.WalPath(target);
        byte[] walBytes = [1, 2, 3, 4];
        await File.WriteAllBytesAsync(wal, walBytes);

        // A volume that reports no file id for the target's -wal: present, with no identity to compare.
        var rekey = () => RekeyAsync(Request(source, target, readEntry: Override(wal, FileEntry.Present(FileKind.FileOrDirectory, id: null))));

        (await rekey.Should().ThrowExactlyAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain(Path.GetFileName(wal)).And.Contain("cannot tell whether").And.Contain("dispose the store")
            .And.NotContain("Move '");
        (await File.ReadAllBytesAsync(wal)).Should().Equal(walBytes, "a refused re-key leaves the target's -wal");
        EventCountUnder(source, OldPassword).Should().Be(LedgerEvents, "a refused re-key leaves every event of the source");
    }

    [Fact]
    public async Task R17_where_no_file_identity_can_be_read_an_in_place_rekey_runs_by_spelling_and_sweeps_a_stale_backup()
    {
        using var folder = new TempDirectory("metatron-rekey-own-", create: true);
        var ledger = Path.Combine(folder.Path, LedgerName);
        SeedLedger(ledger);
        var stale = ledger + StaleBackupSuffix;
        await File.WriteAllTextAsync(stale, "left by an interrupted re-key");

        // A platform that reads no file identity at all: every entry, the ledger's own included, is unreadable.
        var result = await RekeyAsync(Request(ledger, ledger, readEntry: _ => FileEntry.Unreadable));

        result.Performed.Should().BeTrue("a working name that is not the ledger's spelling is no clash, and spelling is all this platform offers");
        File.Exists(stale).Should().BeFalse("the stale backup, spelled apart from the ledger, is swept");
        EventCountUnder(ledger, NewPassword).Should().Be(LedgerEvents, "the ledger opens under the new password with every event");
    }

    // ---------------------------------------------------------------------------------------------------------

    private static EventData Event(int n, string streamId = StreamId) => new()
    {
        StreamId = streamId,
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
    };

    private static SqliteConnectionFactory Factory(string dataSource, string password) =>
        new(new SqliteDatabaseOptions { DataSource = dataSource, Password = password, Pooling = false });

    private static SqliteEventStore OpenLedger(string dataSource, string password) =>
        new(Factory(dataSource, password), new ManualClock(Origin), new MonotonicIdGenerator());

    // Writes a ledger of LedgerEvents events at `dataSource` under the old password and closes it.
    private static void SeedLedger(string dataSource)
    {
        using var store = OpenLedger(dataSource, OldPassword);
        for (var n = 1; n <= LedgerEvents; n++)
            store.Append(Event(n));
    }

    private static void SaveSnapshotThrough(SqliteEventStore store, long throughSequence) =>
        new SqliteSnapshotStore(store).Save(new Snapshot { ProjectionName = Projection, ThroughSequence = throughSequence, State = [0], CreatedAt = Origin });

    // Appends `count` events, saves a snapshot through the last of them, and truncates every event below the next sequence.
    private static void AppendThenTruncateAll(string dataSource, string password, int count)
    {
        using var store = OpenLedger(dataSource, password);
        var last = 0L;
        for (var n = 1; n <= count; n++)
            last = store.Append(Event(n)).Sequence;
        SaveSnapshotThrough(store, last);
        store.Maintenance.TruncateBelow(keepFromSequence: last + 1, coveredThroughSequence: last);
    }

    // The events table's AUTOINCREMENT high-water, read on a connection of the test's own.
    private static long SequenceHighWater(string dataSource, string password)
    {
        using var connection = Factory(dataSource, password).Open();
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT seq FROM sqlite_sequence WHERE name = 'events';";
        return Convert.ToInt64(read.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    // The events the ledger at `dataSource` holds under `password`, or null when that password does not open it.
    private static int? EventCountUnder(string dataSource, string password)
    {
        try
        {
            using var store = OpenLedger(dataSource, password);
            return store.ReadFrom(0).Count;
        }
        catch (StoreOpenException ex) when (ex.Failure == StoreOpenFailure.NotADatabaseOrWrongKey)
        {
            return null;
        }
    }

    // FileIdentity.Read, except that a path with the file name of `file` reads as `entry`. Matched by name, because the
    // re-key reads some paths resolved (on macOS, /private/var/... for /var/...).
    private static Func<string, FileEntry> Override(string file, FileEntry entry)
    {
        var name = Path.GetFileName(file);
        return path => string.Equals(Path.GetFileName(path), name, StringComparison.Ordinal) ? entry : FileIdentity.Read(path);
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

    // `readEntry` is the Target's file identity seam: the re-key reads every file identity it compares with it.
    private static SqliteRekeyRequest Request(string source, string target, Func<string, FileEntry>? readEntry = null) => new()
    {
        Source = new SqliteDatabaseOptions { DataSource = source, Password = OldPassword },
        Target = new SqliteDatabaseOptions { DataSource = target, Password = NewPassword, FileIdentityForTests = readEntry },
    };

    private static Task<SqliteRekeyResult> RekeyAsync(SqliteRekeyRequest request) =>
        SqliteEventStore.RekeyAsync(request, new ManualClock(Origin), new MonotonicIdGenerator());
}
