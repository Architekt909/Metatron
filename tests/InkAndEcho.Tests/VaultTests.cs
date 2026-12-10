using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using Metatron;
using Metatron.Security;
using Metatron.Sqlite;

namespace InkAndEcho.Tests;

/*
  The Archivist's vault — durable replication + restore-on-boot, and the tour's most demanding live beat. It is
  Windows-critical because it hinges on file-handle hygiene: the store's Dispose final-flushes the vault and
  drains the notifier while the connection is still open, then releases every handle so the primary file can be
  DELETED — and only then does restore-on-boot resurrect it. The twist that lands the whole lesson: a chapter
  shredded before the copy is STILL tombstoned after the restore. The vault undoes deletion; nothing undoes a
  shred.
*/
public sealed class VaultTests
{
    private static readonly TimeSpan CatchUpTimeout = TimeSpan.FromSeconds(30);

    // Windows-tagged as well as run everywhere: the "delete the save" step can only fail on a leaked handle where an open
    // file cannot be deleted, which is Windows. On Linux and macOS the delete succeeds regardless, so the push runs
    // this on Windows (`scripts/test-full.cs --windows-only`), where the handle claim has teeth.
    [Fact]
    [Trait("Platform", "Windows")]
    [Trait("Category", "Release")] // 28 s on the Mac, suite of 2026-11-09
    public async Task The_vault_restores_a_deleted_save_and_a_shredded_chapter_stays_tombstoned()
    {
        using var temp = new TempDir();
        var keys = TestKeys.Revocable();
        var db = temp.PathTo("book.db");
        var vault = StoreComposition.VaultDirectory(db);

        // 1. Play with replication on, shred chapter 1, WAIT for the vault to catch up, then dispose (flush).
        await using (var notifier = new EventNotifier())
        {
            using var store = StoreComposition.Open(db, keys, DeterministicProfile.NewClock(), DeterministicProfile.NewIds(), notifier, new FileSystemReplicationSink(vault));
            var campaign = TestCampaign.StartOn(store, seed: 7);
            var (state, engine) = (campaign.State, campaign.Engine);
            campaign.PlayUntil(s => s.Scribe.Chapter >= 2);

            engine.PlayTurn(PlayerAction.Shred(1));

            // Gate the "quit" on the vault being current — never a sleep (the rehearsal discipline).
            (await ReplicationGate.UntilCaughtUpAsync(store, CatchUpTimeout)).Should().BeTrue("the vault must catch up before quitting");
        }

        // 2. Delete the save on stage — this must succeed (a leaked handle would throw).
        StoreComposition.DeleteDatabaseFiles(db);
        File.Exists(db).Should().BeFalse();

        // 3. Restore from the vault.
        (await StoreComposition.RestoreFromVaultAsync(db, keys, vault)).Should().BeTrue("the vault holds a usable copy");
        File.Exists(db).Should().BeTrue();

        // 4. Reopen: verifies clean, and chapter 1 is STILL tombstoned — the shred outlived the restore.
        using var reopened = StoreComposition.Open(db, keys, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        reopened.VerifyIntegrity().IsValid.Should().BeTrue("the restored save's chain re-verifies clean");
        var chapterOne = reopened.ReadStream("ch01");
        chapterOne.Should().NotBeEmpty();
        chapterOne.Should().OnlyContain(e => ShreddedPayload.IsShredded(e.Payload), "the vault undoes deletion; nothing undoes a shred");
    }

    [Fact]
    public async Task Restoring_from_an_empty_vault_returns_false_for_fresh_start_fiction()
    {
        using var temp = new TempDir();
        var keys = TestKeys.Revocable();
        var db = temp.PathTo("book.db");
        var emptyVault = StoreComposition.VaultDirectory(db);
        Directory.CreateDirectory(emptyVault);

        // No copy in the vault ⇒ false (the caller shows fresh-start fiction, never a crash).
        (await StoreComposition.RestoreFromVaultAsync(db, keys, emptyVault)).Should().BeFalse();
    }
}
