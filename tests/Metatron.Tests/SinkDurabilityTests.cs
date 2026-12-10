using Metatron.Sqlite;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// <see cref="DurableFileSystem"/>: the atomic no-clobber publish under first-writer-wins key minting (ADR-0079), and
/// the directory-entry durability helper (Metatron ADR-0029). Flushing a file's
/// CONTENTS does not flush the directory ENTRY that names it on POSIX, so <see cref="DurableFileSystem"/>
/// fsyncs the parent directory after a create/rename in the replication sink, the restore path, and the key
/// file writer. The power-loss EFFECT cannot be observed on CI; these prove the call SUCCEEDS on the running OS
/// (on Unix it resolves libc open/fsync/close and the per-OS O_DIRECTORY constant is accepted by the kernel —
/// a wrong value would fail open() with EINVAL/ENOTDIR) and FAILS LOUD rather than silently when it cannot.
/// End-to-end wiring through the sink is exercised by the durable-replication tests on whichever OS runs them.
/// </summary>
[Trait("Platform", "Windows")] // has a Windows-only branch: `scripts/test-full.cs --windows-only` runs this set on Windows
public sealed class SinkDurabilityTests
{
    [Fact]
    public void PublishNoClobber_atomically_creates_the_final_and_removes_the_temp_when_absent()
    {
        // The atomic publish underneath first-writer-wins key minting (ADR-0079): when the
        // final key path is absent, publishing moves the temp's content into place and leaves no temp behind.
        using var dir = new TempDirectory("metatron-publish-", create: true);
        var temp = Path.Combine(dir.Path, "k.tmp");
        var final = Path.Combine(dir.Path, "k.key");
        File.WriteAllBytes(temp, [1, 2, 3, 4]);

        DurableFileSystem.PublishNoClobber(temp, final).Should().Be(PublishOutcome.Created, "this publish made the final name");

        File.ReadAllBytes(final).Should().Equal([1, 2, 3, 4], "the key content is published under the final name");
        File.Exists(temp).Should().BeFalse("the temp name is dropped once its content lives under the final name");
    }

    [Fact]
    public void PublishNoClobber_refuses_to_replace_an_existing_final_and_preserves_the_winner()
    {
        // The no-clobber guarantee first-mint depends on (ADR-0079): unlike File.Move(overwrite:
        // false) — whose .NET Unix path is a non-atomic LStat-then-rename(2) that SILENTLY replaces — a loser must
        // NOT overwrite the winner's already-published key. The publish reports the name as taken, and the winner's
        // bytes survive.
        using var dir = new TempDirectory("metatron-publish-", create: true);
        var winner = Path.Combine(dir.Path, "k.key");
        var loser = Path.Combine(dir.Path, "k.tmp");
        File.WriteAllBytes(winner, [10, 20, 30]);   // the winner already published its key
        File.WriteAllBytes(loser, [99, 99, 99]);    // the loser trying to publish a different key at the same path

        DurableFileSystem.PublishNoClobber(loser, winner).Should().Be(PublishOutcome.AlreadyExisted, "the loser must not clobber the winner");
        File.ReadAllBytes(winner).Should().Equal([10, 20, 30], "the winner's key must survive byte-for-byte");
    }

    [Fact]
    public void SyncDirectoryEntry_succeeds_after_a_create_and_rename_on_the_running_os()
    {
        // Only the no-throw is observable here (see the class summary): the power-loss effect is not.
        using var dir = new TempDirectory("metatron-dirsync-", create: true);

        // Create + atomically rename a file — exactly the directory-entry change the helper makes durable.
        var temp = Path.Combine(dir.Path, "staged.tmp");
        File.WriteAllText(temp, "payload");
        File.Move(temp, Path.Combine(dir.Path, "published"));

        var act = () => DurableFileSystem.SyncDirectoryEntry(dir.Path);

        act.Should().NotThrow("fsyncing the directory entry must succeed on the running OS (no-op on Windows)");
    }

    [Fact]
    public void SyncDirectoryEntry_fails_loud_on_a_missing_directory_instead_of_silently()
    {
        // A non-existent directory cannot be made durable: on POSIX open() fails (ENOENT) and the helper surfaces
        // a typed IOException rather than swallowing it — swallowing would let a durability watermark advance over
        // a write that is not crash-durable. On Windows the helper is a documented no-op, so there is nothing to
        // fail; assert the Unix contract only where the Unix path actually runs.
        if (OperatingSystem.IsWindows())
            return;

        var missing = Path.Combine(Path.GetTempPath(), "metatron-dirsync-missing-" + Guid.NewGuid().ToString("N"));

        var act = () => DurableFileSystem.SyncDirectoryEntry(missing);

        act.Should().Throw<IOException>("a directory fsync that cannot run must fail closed, never silently");
    }

    [Fact]
    public void CreateDirectoryDurably_syncs_the_parent_of_each_folder_it_creates_top_first_and_none_that_existed()
    {
        // A power loss after a first mint into a new folder chain must not lose a folder's entry in its parent, so each
        // created folder's parent is synced, top first. The seam records the syncs in order; the real fsync is the
        // SyncDirectoryEntry the facts above cover.
        using var dir = new TempDirectory("metatron-dirchain-", create: true);
        var top = Path.Combine(dir.Path, "a");
        var middle = Path.Combine(top, "b");
        var keys = Path.Combine(middle, "keys");
        var synced = new List<string>();

        DurableFileSystem.CreateDirectoryDurably(keys, synced.Add);

        Directory.Exists(keys).Should().BeTrue("the whole chain is created");
        synced.Should().Equal([Path.GetFullPath(dir.Path), Path.GetFullPath(top), Path.GetFullPath(middle)],
            "each created folder's parent is synced, the existing parent first");

        synced.Clear();
        DurableFileSystem.CreateDirectoryDurably(keys, synced.Add);
        synced.Should().BeEmpty("this call created no folder, so it has no new entry to sync");
    }

    [Fact]
    public void CreateDirectoryDurably_creates_a_folder_chain_with_the_real_sync_on_the_running_os()
    {
        using var dir = new TempDirectory("metatron-dirchain-", create: true);
        var keys = Path.Combine(dir.Path, "a", "keys");

        var act = () => DurableFileSystem.CreateDirectoryDurably(keys);

        act.Should().NotThrow("each parent of a created folder can be synced on the running OS");
        Directory.Exists(keys).Should().BeTrue();
    }
}
