using InkAndEcho.Cli;
using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Rendering;
using Metatron.Projections;
using MetatronGameKit.Cli;
using MetatronGameKit.Composition;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Tests;

/*
  `play` driven as a player meets it: through a pipe (keys on a redirected stdin) and on a scripted keyboard (keys
  handed to PlayOneCampaignAsync), with frames to stdout. In the console collection: these tests script stdin or
  capture stdout (see ConsoleCapture).
*/
[Collection(ConsoleCapture.Collection)]
public sealed class AtlasKeyAndWayBackHeldTests
{
    // Eight deliberate waits (SPACE): a wait costs one turn wherever the scribe stands, and eight stay under the
    // Echo's lag (GameRules.Lag), so neither run is caught mid-script.
    private const int Waits = 8;

    private const string Esc = "";

    // Plain text with no screen clear and no --quiet: every frame and overlay is in the captured screen.
    private static readonly TerminalProfile Plain =
        TerminalProfile.Resolve(noColorFlag: true, quietFlag: false, outputRedirected: true, noColorEnv: false);

    [Fact]
    public async Task A_keyboard_run_shows_the_in_play_card_once_and_ESC_returns_to_the_book_with_no_turn_spent()
    {
        using var temp = new TempDir();
        var (withKeys, withKeysKeystore) = (temp.PathTo("with-keys.db"), TestKeys.RevocableChoice());
        var (without, withoutKeystore) = (temp.PathTo("without.db"), TestKeys.RevocableChoice());
        var turnBefore = DriveUntilTheAtlasIsOwned(withKeys, withKeysKeystore);
        DriveUntilTheAtlasIsOwned(without, withoutKeystore).Should().Be(turnBefore, "the two saves are built the same way");

        var waits = new string(' ', Waits);
        var half = Waits / 2;
        var helpThenEsc = PageRenderer.HelpKeyName + Esc;
        var screen = await PlayOnAKeyboardAsync(withKeys, withKeysKeystore, waits[..half] + helpThenEsc + waits[half..]);
        await PlayOnAKeyboardAsync(without, withoutKeystore, waits);

        var (stateWithKeys, eventsWithKeys, atlasWithKeys) = Reopen(withKeys, withKeysKeystore);
        var (stateWithout, eventsWithout, _) = Reopen(without, withoutKeystore);
        stateWithKeys.Scribe.LensesPurchased.Should().Contain(
            LensName.Cartographer, "the save owns the atlas, so an atlas drawn after the help card could show");
        stateWithout.Turn.Should().Be(turnBefore + Waits, "every scripted wait is played");
        eventsWithKeys.Should().Be(eventsWithout, "the help key and its dismissal write no event");
        stateWithKeys.CaptureState().Should().Equal(stateWithout.CaptureState(), "the help key and its dismissal spend no turn");

        var atlasTitle = AtlasOverlay.Lines(atlasWithKeys, stateWithKeys, stateWithKeys.Scribe.Chapter, color: false)
            .First(l => !string.IsNullOrWhiteSpace(l)).Trim();
        Occurrences(screen, "MOVE  " + PageRenderer.Controls).Should().Be(1, "the help card is drawn once");
        Occurrences(screen, PageRenderer.WayBack).Should().Be(1, "the in-play card names the way back, and no atlas footer does");
        screen.Should().NotContain(atlasTitle, "the help key never opens the atlas");
    }

    [Fact]
    public async Task A_piped_run_draws_no_card_and_no_atlas_and_spends_no_turn_on_the_overlay_keys()
    {
        using var temp = new TempDir();
        var (withKeys, withKeysKeystore) = (temp.PathTo("with-keys.db"), TestKeys.RevocableChoice());
        var (without, withoutKeystore) = (temp.PathTo("without.db"), TestKeys.RevocableChoice());
        var turnBefore = DriveUntilTheAtlasIsOwned(withKeys, withKeysKeystore);
        DriveUntilTheAtlasIsOwned(without, withoutKeystore).Should().Be(turnBefore, "the two saves are built the same way");

        var waits = new string(' ', Waits);
        var half = Waits / 2;
        // Each overlay key is followed by a wait, so an overlay that read one key more would swallow a wait.
        var script = waits[..half] + PageRenderer.HelpKeyName + " " + PageRenderer.AtlasKeyName + waits[(half + 1)..];
        var (exit, screen, _) = await PlayThroughAPipeAsync(withKeys, withKeysKeystore, script);
        exit.Should().Be(ExitCodes.Ok);
        (await PlayThroughAPipeAsync(without, withoutKeystore, waits)).Exit.Should().Be(ExitCodes.Ok);

        var (stateWithKeys, eventsWithKeys, atlasWithKeys) = Reopen(withKeys, withKeysKeystore);
        var (stateWithout, eventsWithout, _) = Reopen(without, withoutKeystore);
        stateWithKeys.Scribe.LensesPurchased.Should().Contain(LensName.Cartographer, "the save owns the atlas, so the atlas key has one to open");
        stateWithout.Turn.Should().Be(turnBefore + Waits, "every scripted wait is played");
        eventsWithKeys.Should().Be(eventsWithout, "the overlay keys write no event");
        stateWithKeys.CaptureState().Should().Equal(stateWithout.CaptureState(),
            "the overlay keys spend no turn and consume no scripted key");

        // The atlas is found by the title and footer AtlasOverlay builds, and the help card by its MOVE line.
        var atlasPage = AtlasOverlay.Lines(atlasWithKeys, stateWithKeys, stateWithKeys.Scribe.Chapter, color: false);
        var atlasTitle = atlasPage.First(l => !string.IsNullOrWhiteSpace(l)).Trim();
        var atlasFooter = atlasPage.Last(l => !string.IsNullOrWhiteSpace(l)).Trim();
        screen.Should().NotContain(atlasTitle, "a pipe has no keyboard to page the atlas");
        screen.Should().NotContain(atlasFooter, "a pipe has no keyboard to page the atlas");
        screen.Should().NotContain("MOVE  " + PageRenderer.Controls, "a pipe has no keyboard to dismiss the help card");
    }

    // A real store past the atlas unlock, left unfinished so `play` resumes it into its loop. Seed 48 owns the atlas
    // early and plays on after it. Returns the turn the save stands at.
    private static int DriveUntilTheAtlasIsOwned(string db, KeystoreSelector.KeystoreChoice keys)
    {
        using var store = StoreComposition.Open(db, keys.Provider, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        var campaign = TestCampaign.StartOn(store, seed: 48, name: GameRules.DefaultScribeName);

        campaign.PlayUntil(s => s.Scribe.LensesPurchased.Contains(LensName.Cartographer, StringComparer.Ordinal))
            .Should().BeTrue("the save reaches the atlas unlock");
        campaign.Engine.IsOver.Should().BeFalse("the save is unfinished, so `play` resumes into its loop");
        return campaign.State.Turn;
    }

    // One campaign on a scripted keyboard: `script` is every key the player presses, stdout is captured.
    private static async Task<string> PlayOnAKeyboardAsync(string db, KeystoreSelector.KeystoreChoice keys, string script)
    {
        PlayCommand.CampaignEnd end = default;
        var (_, screen, _) = await ConsoleCapture.RunAsync(async () =>
        {
            end = await PlayCommand.PlayOneCampaignAsync(
                db, keys.Provider, keys.Revocable, StoreComposition.VaultDirectory(db), GameRules.DefaultScribeName,
                seed: null, auto: false, rite: false, delayMs: 0, debug: false, Plain,
                keyboard: new ScriptedInputSource(new StringReader(script)));
            return end.Exit;
        });

        end.Should().Be(new PlayCommand.CampaignEnd(ExitCodes.Ok, BookEnded: false), "the script ends before the book does");
        return screen;
    }

    private static int Occurrences(string text, string part)
    {
        var count = 0;
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    // `play` on a pipe: stdin is the script, stdout is captured, colour is off.
    private static Task<(int Exit, string Out, string Error)> PlayThroughAPipeAsync(
        string db, KeystoreSelector.KeystoreChoice keys, string script) =>
        ConsoleCapture.RunAsync(() => PlayVerb.RunAsync(keys, "play", db, "--no-color"), input: script);

    // The save folded from its log, its event count, and the atlas folded from the same log.
    private static (CampaignState State, long Events, CartographerLens Atlas) Reopen(string db, KeystoreSelector.KeystoreChoice keys)
    {
        using var store = StoreComposition.Open(db, keys.Provider, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        var state = new CampaignState(EventRegistry.PostRebinding());
        new Replayer(store).Rebuild(state);
        return (state, store.LastSequence, AtlasSource.CatchUp(null, store, owned: true)!);
    }
}
