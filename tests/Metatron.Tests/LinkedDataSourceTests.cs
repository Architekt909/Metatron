using System.Runtime.Versioning;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using static Metatron.Tests.Fakes.ReplicationFixture;

namespace Metatron.Tests;

/// <summary>
/// A data source that is a symbolic link to the database file. Driven through such a link, replication and the storage
/// size read the files the open store writes, a re-key replaces the real file and leaves the link a link, and a link
/// that resolves to no file is refused with nothing changed. A link re-pointed while a re-key runs stops it before the
/// swap. A failure after the swap is never an abort: it names the placed ledger, and when the re-key changed the
/// password the same request completes it. A -wal or hot -journal under another spelling of the ledger, which the source's
/// open does not read, refuses a re-key or a raw-key migration with nothing changed. A link fact skips where this account
/// may not create a link; a fact about one system's sidecar names skips on the other system.
/// </summary>
public sealed class LinkedDataSourceTests
{
    private const string OldPassword = "linked-old-password";
    private const string NewPassword = "linked-new-password";

    // The events each re-keyed ledger holds before its re-key.
    private const int LedgerEvents = 3;

    // The events each replicating store appends.
    private const int ReplicatedEvents = 4;

    // The file name every fact gives the real database file and the link to it.
    private const string RealName = "real.db";
    private const string LinkName = "link.db";

    // The re-key's working files beside a database file, as LedgerRekeyTests spells them.
    private const string PartialSuffix = ".rekey.partial";
    private const string LockSuffix = ".rekey.lock";
    private const string StaleBackupSuffix = ".rekey.bak";

    private const string CannotCreateSymbolicLink =
        "Windows lets only an administrator, or a user in Developer Mode, create a symbolic link; every other platform runs this.";

    private const string UnixOnly = "Unix only: this fact reads the sidecar names of SQLite's Unix layer.";

    private const string WindowsOnly = "Windows only: this fact plants a -wal or -journal under the spelling SQLite's Windows layer names it by.";

    /// <summary>The links and spellings a re-key through a link is driven with.</summary>
    public enum LinkLayout
    {
        /// <summary>Source and Target are one link to the real file.</summary>
        SourceAndTargetAreTheLink,

        /// <summary>Source is the link, Target is the real file.</summary>
        SourceIsTheLinkTargetIsTheRealFile,

        /// <summary>Source is the real file, Target is the link.</summary>
        SourceIsTheRealFileTargetIsTheLink,

        /// <summary>Source and Target are the first link of a chain of two links to the real file.</summary>
        ChainOfTwoLinks,

        /// <summary>Source is the real file, Target is a link in another folder whose target is a relative path.</summary>
        RelativeTargetLinkInAnotherFolder,
    }

    /// <summary>Which side of a re-key names a link to a file that does not exist.</summary>
    public enum DanglingSide
    {
        /// <summary>Source and Target are the dangling link: an in-place re-key.</summary>
        SourceInPlace,

        /// <summary>Source is a real ledger, Target is the dangling link.</summary>
        DistinctTarget,
    }

    /// <summary>Which spelling of the ledger owns the -wal or -journal a crash left behind.</summary>
    public enum SidecarOwner
    {
        /// <summary>The sidecar is named for the link, the Target spelling; Source is the real file.</summary>
        TargetLink,

        /// <summary>The sidecar is named for the real file, the Target spelling; Source is the link.</summary>
        RealFile,
    }

    /// <summary>Where a re-key whose Source is a link places the re-keyed ledger.</summary>
    public enum SwapTarget
    {
        /// <summary>Target is the link too: an in-place re-key that replaces the real file.</summary>
        InPlaceThroughTheLink,

        /// <summary>Target is a plain path where no file exists yet: a distinct re-key.</summary>
        NewPlainFile,
    }

    [SkippableFact]
    public async Task R01_a_store_opened_through_a_link_restores_from_a_copy_of_its_replica_to_its_head()
    {
        Skip.If(OperatingSystem.IsWindows(), UnixOnly);
        using var folder = new TempDirectory("metatron-linked-", create: true);
        var link = LinkToNewFile(folder.Path);
        var sinkFolder = Path.Combine(folder.Path, "replica");
        var copyFolder = Path.Combine(folder.Path, "replica-copy");
        var keys = new InMemoryKeyProvider();

        long lastSequence;
        await using (var notifier = new EventNotifier())
        {
            using var store = Open(Options(link, new FileSystemReplicationSink(sinkFolder)), keys, notifier);
            AppendEvents(store, ReplicatedEvents);
            await WaitUntilDurableAsync(store);
            lastSequence = store.LastSequence;

            // The copy is taken while the store is open, so it holds what the replica held while the store ran.
            CopyFolder(sinkFolder, copyFolder);
        }

        var restored = Path.Combine(folder.Path, "restored", "restored.db");
        (await SqliteEventStore.RestoreFromArchiveAsync(Options(restored, new FileSystemReplicationSink(copyFolder))))
            .Should().BeTrue("the copy holds the store's replicated generation");
        using var reopened = Reopen(restored, keys);
        reopened.LastSequence.Should().Be(lastSequence, "the replica holds every event the store reported durable");
    }

    [SkippableFact]
    public async Task R02_the_newest_manifest_of_a_store_opened_through_a_link_records_its_durable_sequence()
    {
        Skip.If(OperatingSystem.IsWindows(), UnixOnly);
        using var folder = new TempDirectory("metatron-linked-", create: true);
        var link = LinkToNewFile(folder.Path);
        var sink = new FileSystemReplicationSink(Path.Combine(folder.Path, "replica"));
        var keys = new InMemoryKeyProvider();

        await using var notifier = new EventNotifier();
        using var store = await OpenAfterFirstBaseAsync(Options(link, sink), keys, notifier);
        AppendEvents(store, ReplicatedEvents);
        var status = await WaitUntilDurableAsync(store);

        var generations = await sink.ListGenerationsAsync();
        generations.Should().NotBeEmpty("the store replicates to the sink");
        var manifest = await sink.ReadManifestAsync(generations[^1]);
        manifest.Should().NotBeNull("the newest generation holds shipped frames, so it records how far they reach");
        manifest!.HeadSequence.Should().Be(status.DurableSequence, "the sink holds every event the store reports durable");
    }

    [SkippableFact]
    public void R03_the_wal_size_of_a_store_opened_through_a_link_is_the_real_wal_and_an_in_memory_store_reports_zero()
    {
        using (var memory = new SqliteEventStore(
            new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = ":memory:" }),
            new ManualClock(Origin), new MonotonicIdGenerator()))
        {
            AppendEvents(memory, LedgerEvents);
            memory.Maintenance.GetStorageStats().WalFileBytes.Should().Be(0, "an in-memory store has no -wal file");
        }

        Skip.If(OperatingSystem.IsWindows(), UnixOnly);
        using var folder = new TempDirectory("metatron-linked-", create: true);
        var link = LinkToNewFile(folder.Path);
        var real = Path.Combine(folder.Path, RealName);

        // The store has no sink, so the two reads below see the -wal at one quiet moment.
        using var store = Open(Options(link), new InMemoryKeyProvider(), notifier: null);
        AppendEvents(store, LedgerEvents);

        var walFileBytes = store.Maintenance.GetStorageStats().WalFileBytes;

        walFileBytes.Should().BePositive("the appends are in the -wal beside the real file")
            .And.Be(new FileInfo(SqliteSidecar.WalPath(real)).Length, "it is the size of the -wal the store writes");
    }

    [SkippableTheory]
    [InlineData(LinkLayout.SourceAndTargetAreTheLink)]
    [InlineData(LinkLayout.SourceIsTheLinkTargetIsTheRealFile)]
    [InlineData(LinkLayout.SourceIsTheRealFileTargetIsTheLink)]
    [InlineData(LinkLayout.ChainOfTwoLinks)]
    [InlineData(LinkLayout.RelativeTargetLinkInAnotherFolder)]
    public async Task R04_an_in_place_rekey_through_a_link_rekeys_the_real_file_and_keeps_every_link(LinkLayout layout)
    {
        using var folder = new TempDirectory("metatron-linked-", create: true);
        var ledger = LayOut(folder.Path, layout);

        var result = await RekeyAsync(Request(ledger.Source, ledger.Target));

        result.Performed.Should().BeTrue();
        foreach (var spelling in ledger.Links.Append(ledger.RealFile).Append(ledger.Source).Append(ledger.Target).Distinct())
        {
            EventCountUnder(spelling, OldPassword).Should().BeNull("'{0}' no longer opens under the old password", spelling);
            EventCountUnder(spelling, NewPassword).Should().Be(LedgerEvents, "'{0}' opens under the new password with every event", spelling);
        }

        foreach (var link in ledger.Links)
            File.ResolveLinkTarget(link, returnFinalTarget: false).Should().NotBeNull("'{0}' is still a link", link);
    }

    [SkippableTheory]
    [InlineData(DanglingSide.SourceInPlace)]
    [InlineData(DanglingSide.DistinctTarget)]
    public async Task R05_a_link_to_a_missing_file_is_refused_and_nothing_is_made_at_its_destination(DanglingSide side)
    {
        using var folder = new TempDirectory("metatron-linked-", create: true);
        var missing = Path.Combine(folder.Path, "missing.db");
        var link = Path.Combine(folder.Path, LinkName);
        Skip.IfNot(TryCreateSymbolicLink(link, missing), CannotCreateSymbolicLink);
        var source = link;
        if (side == DanglingSide.DistinctTarget)
        {
            source = Path.Combine(folder.Path, RealName);
            SeedLedger(source);
        }

        var rekey = () => RekeyAsync(Request(source, link));

        (await rekey.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain(link).And.Contain("does not resolve to a file").And.Contain("RekeyAsync");
        File.Exists(missing).Should().BeFalse("a refused re-key makes no file at the link's destination");
        new FileInfo(link).LinkTarget.Should().Be(missing, "the link is unchanged");
    }

    [SkippableFact]
    public async Task R06_a_lock_held_beside_the_real_file_refuses_a_rekey_through_the_link()
    {
        using var folder = new TempDirectory("metatron-linked-", create: true);
        var link = LinkToNewFile(folder.Path);
        var real = Path.Combine(folder.Path, RealName);
        SeedLedger(real);
        using var held = new FileStream(
            real + LockSuffix, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

        var rekey = () => RekeyAsync(Request(link, link));

        await rekey.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already in progress*");
    }

    [SkippableFact]
    public async Task R07_a_rekey_through_a_link_sweeps_the_leftovers_beside_the_link_and_beside_the_real_file()
    {
        using var folder = new TempDirectory("metatron-linked-", create: true);
        var link = LinkToNewFile(folder.Path);
        var real = Path.Combine(folder.Path, RealName);
        SeedLedger(real);
        string[] leftovers = [link + PartialSuffix, link + StaleBackupSuffix, real + PartialSuffix, real + StaleBackupSuffix];
        foreach (var leftover in leftovers)
            await File.WriteAllTextAsync(leftover, "left by an interrupted re-key");

        var result = await RekeyAsync(Request(link, link));

        result.Performed.Should().BeTrue();
        leftovers.Where(File.Exists).Should().BeEmpty("a re-key sweeps the leftovers beside both names of the ledger");
    }

    [SkippableFact]
    public async Task R08_a_rekey_clears_empty_sidecars_at_the_name_sqlite_gives_the_target()
    {
        using var folder = new TempDirectory("metatron-linked-", create: true);
        var link = LinkToNewFile(folder.Path);
        var real = Path.Combine(folder.Path, RealName);
        SeedLedger(real);

        // The name SQLite gives the Target: the spelling's full path on Windows, the real file on Unix
        // (DatabaseFileLocation.SqliteName).
        var sqliteName = OperatingSystem.IsWindows() ? Path.GetFullPath(link) : real;
        string[] planted = [SqliteSidecar.WalPath(sqliteName), SqliteSidecar.SharedMemoryPath(sqliteName)];
        foreach (var sidecar in planted)
            await File.WriteAllBytesAsync(sidecar, []);

        var result = await RekeyAsync(Request(real, link));

        result.Performed.Should().BeTrue();
        planted.Where(File.Exists).Should().BeEmpty("the sidecars of the replaced file are cleared");
    }

    [SkippableFact]
    public async Task R09_a_target_on_a_network_filesystem_is_refused_before_any_working_file_is_made()
    {
        using var folder = new TempDirectory("metatron-linked-", create: true);
        var link = LinkToNewFile(folder.Path);
        var real = Path.Combine(folder.Path, RealName);
        SeedLedger(real);
        var before = await File.ReadAllBytesAsync(real);

        var rekey = () => RekeyAsync(Request(link, link, targetProbe: _ => NetworkProbeResult.Network));

        (await rekey.Should().ThrowAsync<StoreOpenException>()).Which.Message.Should()
            .Contain(link).And.NotContain(PartialSuffix);
        string[] workingFiles = [link + PartialSuffix, link + LockSuffix, real + PartialSuffix, real + LockSuffix];
        workingFiles.Where(File.Exists).Should().BeEmpty("a refused re-key makes no working file beside either name");
        (await File.ReadAllBytesAsync(real)).Should().Equal(before, "a refused re-key leaves the ledger untouched");
    }

    [SkippableFact]
    [UnsupportedOSPlatform("windows")] // Tells the platform analyzer the mode-bit calls below are never reached on Windows.
    public async Task R10_a_rekey_through_a_link_to_a_file_in_a_read_only_folder_is_refused_naming_that_folder()
    {
        Skip.If(OperatingSystem.IsWindows(), UnixOnly);
        using var folder = new TempDirectory("metatron-linked-", create: true);
        var readOnlyFolder = Directory.CreateDirectory(Path.Combine(folder.Path, "read-only-ledger-folder")).FullName;
        var linkFolder = Directory.CreateDirectory(Path.Combine(folder.Path, "writable-link-folder")).FullName;
        var real = Path.Combine(readOnlyFolder, RealName);
        var link = Path.Combine(linkFolder, LinkName);
        SeedLedger(real);
        Skip.IfNot(TryCreateSymbolicLink(link, real), CannotCreateSymbolicLink);
        var before = await File.ReadAllBytesAsync(real);
        var mode = File.GetUnixFileMode(readOnlyFolder);
        File.SetUnixFileMode(readOnlyFolder, ReadAndSearchForAll);
        try
        {
            // A process with the privilege to ignore file modes (root) writes the folder anyway: nothing to observe.
            Skip.If(Environment.IsPrivilegedProcess, "This process may write a folder with no write permission (it runs as root).");

            var rekey = () => RekeyAsync(Request(link, link));

            (await rekey.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
                .Contain(link).And.Contain(Path.GetFileName(readOnlyFolder)).And.Contain("permission denied");
        }
        finally
        {
            File.SetUnixFileMode(readOnlyFolder, mode);
        }

        (await File.ReadAllBytesAsync(real)).Should().Equal(before, "a refused re-key leaves the ledger untouched");
        File.ResolveLinkTarget(link, returnFinalTarget: false).Should().NotBeNull("the link is still a link");
    }

    [SkippableFact]
    public async Task R11_a_link_repointed_while_the_rekey_builds_stops_it_before_the_swap()
    {
        using var folder = new TempDirectory("metatron-linked-", create: true);
        var link = LinkToNewFile(folder.Path);
        var real = Path.Combine(folder.Path, RealName);
        var other = Path.Combine(folder.Path, "other.db");
        SeedLedger(real);
        SeedLedger(other);
        var realBefore = await File.ReadAllBytesAsync(real);
        var otherBefore = await File.ReadAllBytesAsync(other);

        // Once the re-keyed copy of real.db is built, the link is made to lead to another ledger.
        void RepointLinkOnceBuilt(string step)
        {
            if (step is not SqliteLedgerRekey.RekeyStep.Built)
                return;
            File.Delete(link);
            File.CreateSymbolicLink(link, other);
        }

        var rekey = () => RekeyAsync(Request(link, link, step: RepointLinkOnceBuilt));

        (await rekey.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain(link).And.Contain("before the swap");
        (await File.ReadAllBytesAsync(real)).Should().Equal(realBefore, "the ledger the re-key read is not replaced");
        (await File.ReadAllBytesAsync(other)).Should().Equal(otherBefore, "the ledger the link now leads to is not replaced");
        Directory.EnumerateFiles(folder.Path, "*" + PartialSuffix + "*").Should().BeEmpty("a stopped re-key leaves no working copy");
    }

    [SkippableTheory]
    [InlineData(SwapTarget.InPlaceThroughTheLink)]
    [InlineData(SwapTarget.NewPlainFile)]
    public async Task R12_a_failure_after_the_swap_names_the_placed_ledger_and_the_same_request_completes_it(SwapTarget swapTarget)
    {
        using var folder = new TempDirectory("metatron-linked-", create: true);
        var link = LinkToNewFile(folder.Path);
        SeedLedger(Path.Combine(folder.Path, RealName));
        var target = swapTarget == SwapTarget.InPlaceThroughTheLink ? link : Path.Combine(folder.Path, "rekeyed.db");
        var cause = new IOException("the folder of the placed ledger could not be synced");

        var failed = () => RekeyAsync(Request(link, target, step: ThrowAt(SqliteLedgerRekey.RekeyStep.Placed, cause)));

        // Exactly IOException: a failure after the swap is never a LedgerRekeyAbortedException or another subclass.
        var thrown = (await failed.Should().ThrowExactlyAsync<IOException>()).Which;
        thrown.Message.Should().Contain(target).And.Contain("not proven to survive a power loss").And.Contain("Keep the old keys")
            .And.Contain("Restart the machine");
        thrown.InnerException.Should().BeSameAs(cause);

        var steps = new List<string>();
        var result = await RekeyAsync(Request(link, target, step: steps.Add));

        result.Performed.Should().BeFalse("the first run placed the re-keyed ledger");
        steps.Should().Contain(SqliteLedgerRekey.RekeyStep.Synced, "the second run syncs the folder of the placed ledger");
        EventCountUnder(target, NewPassword).Should().Be(LedgerEvents, "the placed ledger opens under the new password");
    }

    [SkippableTheory]
    [InlineData(SidecarOwner.TargetLink)]
    [InlineData(SidecarOwner.RealFile)]
    public async Task R13_an_in_place_rekey_refuses_a_wal_its_source_does_not_read_until_its_owner_opens_it_once(SidecarOwner owner)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), WindowsOnly);
        using var origin = new TempDirectory("metatron-linked-origin-", create: true);
        using var folder = new TempDirectory("metatron-linked-", create: true);
        var link = LinkToNewFile(folder.Path);
        var real = Path.Combine(folder.Path, RealName);
        var (source, target, ownerSpelling) = owner == SidecarOwner.TargetLink ? (real, link, link) : (link, real, real);
        var wal = SqliteSidecar.WalPath(ownerSpelling);

        // A crash image: the database file and its -wal, copied while the store that wrote them is still open.
        var originFile = Path.Combine(origin.Path, "origin.db");
        using (var store = OpenLedger(originFile, OldPassword))
        {
            AppendEvents(store, LedgerEvents);
            LockFreeCopy.Copy(originFile, real);
            LockFreeCopy.Copy(SqliteSidecar.WalPath(originFile), wal);
        }

        var walBefore = await File.ReadAllBytesAsync(wal);

        var refused = () => RekeyAsync(Request(source, target));

        (await refused.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain(wal).And.Contain("Nothing was changed");
        (await File.ReadAllBytesAsync(wal)).Should().Equal(walBefore, "a refused re-key leaves the -wal untouched");
        EventCountUnder(ownerSpelling, OldPassword).Should().Be(LedgerEvents, "the -wal's owner reads every event");

        var result = await RekeyAsync(Request(source, target));

        result.Performed.Should().BeTrue("the owner's open moved the -wal into the database");
        result.EventCount.Should().Be(LedgerEvents);
        EventCountUnder(target, NewPassword).Should().Be(LedgerEvents, "the re-keyed ledger holds every event");
    }

    [SkippableFact]
    public async Task R13_an_empty_wal_beside_the_real_file_is_no_refusal()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), WindowsOnly);
        using var folder = new TempDirectory("metatron-linked-", create: true);
        var link = LinkToNewFile(folder.Path);
        var real = Path.Combine(folder.Path, RealName);
        SeedLedger(real);
        await File.WriteAllBytesAsync(SqliteSidecar.WalPath(real), []);

        var result = await RekeyAsync(Request(link, real));

        result.Performed.Should().BeTrue("an empty -wal holds no writes the source misses");
        result.EventCount.Should().Be(LedgerEvents);
    }

    [SkippableFact]
    public async Task R14_an_in_place_rerun_whose_folder_sync_fails_again_reports_the_placed_ledger_not_an_abort()
    {
        using var folder = new TempDirectory("metatron-linked-", create: true);
        var link = LinkToNewFile(folder.Path);
        SeedLedger(Path.Combine(folder.Path, RealName));
        var cause = new IOException("the folder of the placed ledger could not be synced");

        // One request, run twice, whose folder sync fails both times.
        var request = Request(link, link, step: ThrowAt(SqliteLedgerRekey.RekeyStep.Synced, cause));
        var rekey = () => RekeyAsync(request);
        await rekey.Should().ThrowExactlyAsync<IOException>("the first run placed the ledger and its sync failed");

        // Exactly IOException: the second run finds the ledger re-keyed, so its failed sync is no abort of a build.
        var thrown = (await rekey.Should().ThrowExactlyAsync<IOException>()).Which;
        thrown.InnerException.Should().BeSameAs(cause);
        thrown.Message.Should().Contain(link).And.NotContain("source is untouched");
        EventCountUnder(link, OldPassword).Should().BeNull("the ledger is the re-keyed one, so the old password does not open it");
        EventCountUnder(link, NewPassword).Should().Be(LedgerEvents, "the re-keyed ledger opens under the new password");
    }

    [SkippableFact]
    public async Task R15_a_failure_after_the_swap_of_a_rekey_that_keeps_the_password_promises_no_noop_rerun()
    {
        using var folder = new TempDirectory("metatron-linked-", create: true);
        var link = LinkToNewFile(folder.Path);
        SeedLedger(Path.Combine(folder.Path, RealName));
        var newChainKey = new TestKeyVault("linked-new-chain").NonRevocable();

        // The password stays; only the chain moves from unkeyed to keyed. One request, run twice.
        var request = new SqliteRekeyRequest
        {
            Source = new SqliteDatabaseOptions { DataSource = link, Password = OldPassword },
            Target = new SqliteDatabaseOptions
            {
                DataSource = link,
                Password = OldPassword,
                RekeyStepForTests = ThrowAt(SqliteLedgerRekey.RekeyStep.Synced, new IOException("the folder could not be synced")),
            },
            NewChainKeyProvider = newChainKey,
        };
        var rekey = () => RekeyAsync(request);

        var placed = (await rekey.Should().ThrowExactlyAsync<IOException>()).Which;
        var rerun = await Record.ExceptionAsync(rekey);

        using (var reopened = new SqliteEventStore(
            new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = link, Password = OldPassword, Pooling = false }),
            new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: newChainKey))
        {
            reopened.VerifyIntegrity(1, long.MaxValue).IsValid.Should().BeTrue("the re-run leaves the re-chained ledger whole");
            reopened.ReadFrom(0).Should().HaveCount(LedgerEvents);
        }

        // The old password still opens the ledger, so the same request reads it as a source to re-key, not as a
        // completed re-key: the error after the swap must not promise that the re-run is a no-op.
        placed.Message.Should().NotContain(
            "Performed = false", "the same request run again ended with {0}", rerun?.GetType().Name ?? "a result");
    }

    [SkippableFact]
    public async Task R16_a_retry_onto_a_completed_distinct_target_refuses_writes_its_source_does_not_read()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), WindowsOnly);
        using var origin = new TempDirectory("metatron-linked-origin-", create: true);
        using var folder = new TempDirectory("metatron-linked-", create: true);
        var link = LinkToNewFile(folder.Path);
        var real = Path.Combine(folder.Path, RealName);
        var target = Path.Combine(folder.Path, "rekeyed.db");
        var wal = SqliteSidecar.WalPath(real);
        var originFile = Path.Combine(origin.Path, "origin.db");
        SeedLedger(originFile);
        File.Copy(originFile, real);

        (await RekeyAsync(Request(link, target))).Performed.Should().BeTrue("the first run builds the distinct target");

        // A crash image: a store opened through the real file appends one more event and stops before it closes, so the
        // event is only in the real file's -wal, which an open through the link does not read on Windows.
        using (var store = OpenLedger(originFile, OldPassword, idPrefix: "late-"))
        {
            AppendEvents(store, 1);
            LockFreeCopy.Copy(originFile, real);
            LockFreeCopy.Copy(SqliteSidecar.WalPath(originFile), wal);
        }

        var walBefore = await File.ReadAllBytesAsync(wal);

        var retry = () => RekeyAsync(Request(link, target));

        // A refusal, never Performed = false: the target lacks the event in the -wal.
        (await retry.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain(wal).And.Contain("Nothing was changed");
        (await File.ReadAllBytesAsync(wal)).Should().Equal(walBefore, "a refused re-key leaves the -wal untouched");
    }

    [SkippableTheory]
    [InlineData(SidecarOwner.TargetLink)]
    [InlineData(SidecarOwner.RealFile)]
    public async Task R17_an_in_place_rekey_refuses_a_hot_journal_its_source_does_not_read(SidecarOwner owner)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), WindowsOnly);
        using var folder = new TempDirectory("metatron-linked-", create: true);
        var link = LinkToNewFile(folder.Path);
        var real = Path.Combine(folder.Path, RealName);
        var (source, target, ownerSpelling) = owner == SidecarOwner.TargetLink ? (real, link, link) : (link, real, real);
        var journal = SqliteSidecar.RollbackJournalPath(ownerSpelling);
        PlantHotJournal(real, journal);
        new FileInfo(journal).Length.Should().BePositive("the crash image holds a rollback journal");
        var realBefore = await File.ReadAllBytesAsync(real);
        var journalBefore = await File.ReadAllBytesAsync(journal);

        var rekey = () => RekeyAsync(Request(source, target));

        (await rekey.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain(journal).And.Contain("Nothing was changed");
        (await File.ReadAllBytesAsync(journal)).Should().Equal(journalBefore, "a refused re-key leaves the -journal untouched");
        (await File.ReadAllBytesAsync(real)).Should().Equal(realBefore, "a refused re-key leaves the ledger untouched");
    }

    [SkippableFact]
    public async Task R18_a_raw_key_migration_through_a_link_refuses_a_hot_journal_beside_the_real_file()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), WindowsOnly);
        using var folder = new TempDirectory("metatron-linked-", create: true);
        var link = LinkToNewFile(folder.Path);
        var real = Path.Combine(folder.Path, RealName);
        var journal = SqliteSidecar.RollbackJournalPath(real);
        PlantHotJournal(real, journal);
        new FileInfo(journal).Length.Should().BePositive("the crash image holds a rollback journal");
        var realBefore = await File.ReadAllBytesAsync(real);
        var journalBefore = await File.ReadAllBytesAsync(journal);

        var migrate = () => SqliteEventStore.MigrateToRawKeyAsync(
            new SqliteDatabaseOptions { DataSource = link, Password = OldPassword, Pooling = false },
            Enumerable.Range(0, 32).Select(i => (byte)(i + 1)).ToArray());

        (await migrate.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain(journal).And.Contain("Nothing was changed");
        (await File.ReadAllBytesAsync(journal)).Should().Equal(journalBefore, "a refused migration leaves the -journal untouched");
        (await File.ReadAllBytesAsync(real)).Should().Equal(realBefore, "a refused migration leaves the ledger untouched");
    }

    // ---------------------------------------------------------------------------------------------------------

    // Owner, group and others may read and search the folder; nobody may write it.
    private static UnixFileMode ReadAndSearchForAll =>
        UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    // The spellings of one ledger: what the re-key is given, the real file, and every link created for the layout.
    private sealed record LinkedLedger(string Source, string Target, string RealFile, IReadOnlyList<string> Links);

    // Seeds a ledger at <folder>/ledger/real.db and creates the links `layout` names; skips when a link cannot be made.
    private static LinkedLedger LayOut(string folder, LinkLayout layout)
    {
        var ledgerFolder = Directory.CreateDirectory(Path.Combine(folder, "ledger")).FullName;
        var real = Path.Combine(ledgerFolder, RealName);
        SeedLedger(real);
        var link = Path.Combine(ledgerFolder, LinkName);
        switch (layout)
        {
            case LinkLayout.SourceAndTargetAreTheLink:
                CreateLinkOrSkip(link, real);
                return new LinkedLedger(link, link, real, [link]);
            case LinkLayout.SourceIsTheLinkTargetIsTheRealFile:
                CreateLinkOrSkip(link, real);
                return new LinkedLedger(link, real, real, [link]);
            case LinkLayout.SourceIsTheRealFileTargetIsTheLink:
                CreateLinkOrSkip(link, real);
                return new LinkedLedger(real, link, real, [link]);
            case LinkLayout.ChainOfTwoLinks:
                var first = Path.Combine(ledgerFolder, "first.db");
                var second = Path.Combine(ledgerFolder, "second.db");
                CreateLinkOrSkip(second, real);
                CreateLinkOrSkip(first, second);
                return new LinkedLedger(first, first, real, [first, second]);
            case LinkLayout.RelativeTargetLinkInAnotherFolder:
                var otherFolder = Directory.CreateDirectory(Path.Combine(folder, "other")).FullName;
                var relativeLink = Path.Combine(otherFolder, LinkName);
                CreateLinkOrSkip(relativeLink, Path.GetRelativePath(otherFolder, real));
                return new LinkedLedger(real, relativeLink, real, [relativeLink]);
            default:
                throw new ArgumentOutOfRangeException(nameof(layout), layout, "not a link layout");
        }
    }

    // Creates <folder>/link.db as a link to <folder>/real.db, which does not exist yet; skips when a link cannot be made.
    private static string LinkToNewFile(string folder)
    {
        var link = Path.Combine(folder, LinkName);
        CreateLinkOrSkip(link, Path.Combine(folder, RealName));
        return link;
    }

    private static void CreateLinkOrSkip(string link, string target) =>
        Skip.IfNot(TryCreateSymbolicLink(link, target), CannotCreateSymbolicLink);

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

    // Copies every file under `from` to the same relative path under `to`.
    private static void CopyFolder(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }
    }

    private static void AppendEvents(SqliteEventStore store, int count)
    {
        for (var i = 0; i < count; i++)
            store.Append(Event($$"""{"n":{{i}}}"""));
    }

    private static Task<ReplicationStatus> WaitUntilDurableAsync(SqliteEventStore store) =>
        ReplicationWait.UntilAsync(
            store, s => s is { IsFaulted: false } && s.DurableSequence == s.LastSequence, Waits.HangCeiling,
            "the pump ships every appended event");

    // `idPrefix` keeps the ids of a later writer to the same ledger apart from the first writer's (ids are unique).
    private static SqliteEventStore OpenLedger(
        string dataSource, string password, SqliteJournalMode journalMode = SqliteJournalMode.Wal, string idPrefix = "evt-") =>
        new(new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = dataSource,
            Password = password,
            Pooling = false,
            JournalMode = journalMode,
        }),
            new ManualClock(Origin), new MonotonicIdGenerator(idPrefix));

    // A crash image of a rollback-journal ledger: `real` gets a ledger of LedgerEvents events, and `journal` the hot
    // rollback journal of a write transaction on it that was still open, both copied while it was.
    private static void PlantHotJournal(string real, string journal)
    {
        using var origin = new TempDirectory("metatron-linked-origin-", create: true);
        var originFile = Path.Combine(origin.Path, "origin.db");
        using (var store = OpenLedger(originFile, OldPassword, SqliteJournalMode.Delete))
            AppendEvents(store, LedgerEvents);

        using var writer = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = originFile,
            Password = OldPassword,
            Pooling = false,
            JournalMode = SqliteJournalMode.Delete,
        }).Open();
        using var write = writer.CreateCommand();
        // The first page this transaction changes is copied into the -journal before the change, so the journal is
        // non-empty while the transaction is open; the transaction is never committed.
        write.CommandText = "BEGIN IMMEDIATE; CREATE TABLE crash_image (x);";
        write.ExecuteNonQuery();
        LockFreeCopy.Copy(originFile, real);
        LockFreeCopy.Copy(SqliteSidecar.RollbackJournalPath(originFile), journal);
    }

    // Writes a ledger of LedgerEvents events at `dataSource` under the old password and closes it.
    private static void SeedLedger(string dataSource)
    {
        using var store = OpenLedger(dataSource, OldPassword);
        AppendEvents(store, LedgerEvents);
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

    // `step` is the Target's re-key seam, called at each SqliteLedgerRekey.RekeyStep the re-key reaches.
    private static SqliteRekeyRequest Request(
        string source, string target, Func<string, NetworkProbeResult>? targetProbe = null, Action<string>? step = null) => new()
        {
            Source = new SqliteDatabaseOptions { DataSource = source, Password = OldPassword },
            Target = new SqliteDatabaseOptions
            {
                DataSource = target,
                Password = NewPassword,
                NetworkProbeForTests = targetProbe,
                RekeyStepForTests = step,
            },
        };

    // A re-key step seam that throws `cause` when the re-key reaches step `at`.
    private static Action<string> ThrowAt(string at, Exception cause) => step =>
    {
        if (string.Equals(step, at, StringComparison.Ordinal))
            throw cause;
    };

    private static Task<SqliteRekeyResult> RekeyAsync(SqliteRekeyRequest request) =>
        SqliteEventStore.RekeyAsync(request, new ManualClock(Origin), new MonotonicIdGenerator());
}
