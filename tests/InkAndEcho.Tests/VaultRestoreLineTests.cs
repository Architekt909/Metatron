using InkAndEcho.Composition;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Rendering;
using Metatron.Projections;
using MetatronGameKit.Cli;

namespace InkAndEcho.Tests;

/*
  Restore-on-boot, through `play`: a save that is gone but has a vault copy is brought back before the Oath, and the
  player is told so. The vault mechanics themselves (replication, the shred surviving a restore) are VaultTests'.

  In the console collection: it reads what the boot prints (see ConsoleCapture). The book is recorded with every other book the
  console collection reads (ConsoleBooks), so the serialized chain waits only on the boot it reads.
*/
[Collection(ConsoleCapture.Collection)]
public sealed class VaultRestoreLineTests(ConsoleBooks shelves)
{
    private readonly VaultRestoreBooks _books = shelves.VaultRestore;

    [Fact]
    public async Task A_deleted_save_is_restored_from_its_vault_on_boot_and_the_player_is_told()
    {
        var (db, keys) = (_books.PathOf("book"), _books.Keys);
        var before = Fold(db, keys);

        StoreComposition.DeleteDatabaseFiles(db);
        File.Exists(db).Should().BeFalse("the premise: the save is gone, and only its vault remains");

        // A plain `play` on the finished book: it restores, speaks the Oath, shows the ending and returns (the test
        // host's stdin is redirected, so nothing waits for a key).
        var (exit, output, _) = await ConsoleCapture.RunAsync(() => PlayVerb.RunAsync(keys, "play", db));

        exit.Should().Be(ExitCodes.Ok);
        output.Should().Contain(FlavorBank.VaultRestored, "a save brought back from the vault must say so, not appear by magic");
        Fold(db, keys).CaptureState().Should().Equal(before.CaptureState(), "the restored book is the book that was played");
    }

    private static CampaignState Fold(string db, MetatronGameKit.Composition.KeystoreSelector.KeystoreChoice keys)
    {
        using var store = StoreComposition.Open(db, keys.Provider, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        var state = new CampaignState(EventRegistry.PostRebinding());
        new Replayer(store).Rebuild(state);
        return state;
    }
}

// A finished seed-8 book with its vault, recorded through `play --quiet` on a revocable keystore; the one test that
// reads it deletes the save.
public sealed class VaultRestoreBooks : Bookshelf
{
    public VaultRestoreBooks() => Add("book", db => Played(args => PlayVerb.RunAsync(Keys, args), db, 8));

    internal MetatronGameKit.Composition.KeystoreSelector.KeystoreChoice Keys { get; } = TestKeys.RevocableChoice();
}
