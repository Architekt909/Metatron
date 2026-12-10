using InkAndEcho.Cli;
using InkAndEcho.Composition;
using InkAndEcho.Engine;
using MetatronGameKit.Cli;
using MetatronGameKit.Composition;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Tests;

/*
  The new-book offer after a campaign: it follows only a book that ended, and only ENTER takes it.
*/
public sealed class NewBookOfferTests
{
    [Fact]
    public void Enter_after_a_book_that_ended_starts_a_new_book() =>
        PlayCommand.StartsNewBook(bookEnded: true, () => ConsoleKey.Enter).Should().BeTrue();

    [Theory]
    [InlineData(ConsoleKey.X)]
    [InlineData(ConsoleKey.Spacebar)]
    [InlineData(ConsoleKey.Q)]
    [InlineData(ConsoleKey.Escape)]
    public void Any_other_key_after_a_book_that_ended_leaves_the_save(ConsoleKey key) =>
        PlayCommand.StartsNewBook(bookEnded: true, () => key).Should().BeFalse("only ENTER deletes the finished save");

    [Fact]
    public void A_book_the_player_quit_gets_no_offer_and_no_new_book()
    {
        var offered = false;

        var starts = PlayCommand.StartsNewBook(bookEnded: false, () =>
        {
            offered = true;
            return ConsoleKey.Enter;
        });

        starts.Should().BeFalse("an unfinished save is the player's game in progress");
        offered.Should().BeFalse("a book the player quit is not followed by the offer");
    }
}

// The campaign reports whether its book ended. In the console collection: it scripts stdin.
[Collection(ConsoleCapture.Collection)]
public sealed class CampaignEndTests(ConsoleBooks shelves)
{
    private static readonly TerminalProfile Quiet =
        TerminalProfile.Resolve(noColorFlag: true, quietFlag: true, outputRedirected: true, noColorEnv: false);

    [Fact]
    public async Task Quitting_mid_book_reports_a_book_that_did_not_end()
    {
        using var temp = new TempDir();
        var db = temp.PathTo("book.db");
        var keys = TestKeys.RevocableChoice();

        var end = await PlayCampaignAsync(db, keys, seed: 5, script: Moves + "q" + After);

        end.Should().Be(new PlayCommand.CampaignEnd(ExitCodes.Ok, BookEnded: false));
        var saved = ScriptedPlayTests.Fold(db, keys);
        saved.Turn.Should().Be(await TurnAfterAsync(Moves), "q stops the campaign, so the moves after it are never read");
        saved.RunEnded.Should().BeFalse();
    }

    [Fact]
    public async Task The_moves_after_the_quit_would_play_turns_had_they_been_read() =>
        (await TurnAfterAsync(Moves + After)).Should().BeGreaterThan(await TurnAfterAsync(Moves),
            "otherwise the quit test cannot tell a handled q from the end of the script");

    private const string Moves = "llllllll";
    private const string After = "llll";

    // The saved turn after a fresh seed-5 book plays `script` to the end of its input.
    private static async Task<int> TurnAfterAsync(string script)
    {
        using var temp = new TempDir();
        var db = temp.PathTo("book.db");
        var keys = TestKeys.RevocableChoice();
        await PlayCampaignAsync(db, keys, seed: 5, script: script);
        return ScriptedPlayTests.Fold(db, keys).Turn;
    }

    [Fact]
    public async Task Reopening_a_finished_book_reports_a_book_that_ended()
    {
        var (db, keys) = shelves.Script.Book("finished");

        var end = await PlayCampaignAsync(db, keys, seed: null, script: string.Empty);

        end.Should().Be(new PlayCommand.CampaignEnd(ExitCodes.Ok, BookEnded: true));
    }

    private const string FirstHalf = "lljlljllkllj" + "lljlljllkllj";
    private const string SecondHalf = "lllkllljllkl" + "jjjjkkkkhhhhllll" + "lllkllljllkl";

    [Fact]
    public async Task Reopening_a_seed_zero_book_plays_on_the_map_it_recorded()
    {
        var keys = TestKeys.RevocableChoice();

        using var whole = new TempDir();
        await PlayCampaignAsync(whole.PathTo("book.db"), keys, seed: 0, script: FirstHalf + SecondHalf);
        var straight = ScriptedPlayTests.Fold(whole.PathTo("book.db"), keys);

        using var split = new TempDir();
        var db = split.PathTo("book.db");
        await PlayCampaignAsync(db, keys, seed: 0, script: FirstHalf + "q");
        await PlayCampaignAsync(db, keys, seed: 1, script: SecondHalf);
        var reopened = ScriptedPlayTests.Fold(db, keys);

        reopened.Seed.Should().Be(0UL);
        reopened.StateSnapshot().Should().Be(straight.StateSnapshot(),
            "a reopen on the recorded map plays the second half, Echo included, exactly as one unbroken session does");
    }

    private static async Task<PlayCommand.CampaignEnd> PlayCampaignAsync(
        string db, KeystoreSelector.KeystoreChoice keys, ulong? seed, string script)
    {
        PlayCommand.CampaignEnd end = default;
        await ConsoleCapture.RunAsync(
            async () =>
            {
                end = await PlayCommand.PlayOneCampaignAsync(
                    db, keys.Provider, keys.Revocable, StoreComposition.VaultDirectory(db), GameRules.DefaultScribeName,
                    seed, auto: false, rite: false, delayMs: 0, debug: false, Quiet, keyboard: null);
                return end.Exit;
            },
            input: script);
        return end;
    }
}
