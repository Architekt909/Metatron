using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Rendering;
using Metatron.Projections;
using MetatronGameKit.Cli;
using MetatronGameKit.Composition;

namespace InkAndEcho.Tests;

/*
  `play` driven the way a script drives it: keys through a redirected stdin, frames to stdout. The play loop shares ONE
  IInputSource with the turn loop, so anything that read a key it should not have - a paging overlay, a prompt - would
  shift every scripted key downstream and silently break the screen-transcript golden and the spawned-executable tests.

  In the console collection: these script stdin and capture stdout (see ConsoleCapture). The books are built side by
  side with every other book the console collection reads (ConsoleBooks), each on a keystore the test hands to
  `play`, so the machine's own keystore decides nothing and the same saves are built on every machine.
*/
[Collection(ConsoleCapture.Collection)]
public sealed class ScriptedPlayTests(ConsoleBooks shelves)
{
    private readonly ScriptBooks _books = shelves.Script;

    // Eight deliberate waits (SPACE). A wait costs exactly one turn wherever the scribe stands - a step can bump a
    // wall and cost nothing - so one key the overlay swallowed would leave the two books a turn apart. Eight stays
    // under the Echo's lag (GameRules.Lag), so neither run is caught mid-script. The overlay keys go after the first
    // half, each followed by a wait, so an overlay that read one key more would swallow a wait.
    private const int Waits = 8;

    [Fact]
    [Trait("Category", "Release")] // 13 s on the Mac, suite of 2026-11-09
    public async Task A_scripted_run_folds_the_same_whether_or_not_it_presses_the_overlay_keys()
    {
        // THE SAVES ARE BUILT PAST THE UNLOCK FIRST, which is the whole difficulty: a short scripted run never reaches
        // the unlock, so before it the atlas key finds no atlas to open, and the atlas road goes untested.
        // And they are left UNFINISHED: a finished save returns before the play loop starts and reads no key.
        //
        // Two saves built the same deterministic way, rather than one save and a copy: a copy would carry the key
        // folder along, and on a keystore that finds keys by the save's full path the copy would find none.
        var (owned, ownedKeys) = _books.Book("owned");
        var (twin, twinKeys) = _books.Book("twin");
        var turnBefore = _books.TurnBeforeTheScript;
        Fold(twin, twinKeys).Turn.Should().Be(turnBefore, "the two saves are built the same way");

        var waits = new string(' ', Waits);
        var half = Waits / 2;
        var script = waits[..half] + PageRenderer.HelpKeyName + " " + PageRenderer.AtlasKeyName + waits[(half + 1)..];
        (await PlayScriptAsync(owned, ownedKeys, script)).Should().Be(ExitCodes.Ok);
        (await PlayScriptAsync(twin, twinKeys, waits)).Should().Be(ExitCodes.Ok);

        var withKey = Fold(owned, ownedKeys);
        var without = Fold(twin, twinKeys);
        withKey.Scribe.LensesPurchased.Should().Contain(LensName.Cartographer, "the save must really own the lens, or this test proves nothing");
        without.Turn.Should().Be(turnBefore + Waits, "every scripted wait must have been played, or the comparison below proves nothing");
        withKey.CaptureState().Should().Equal(without.CaptureState(),
            "on a pipe the overlay keys cost no turn and consume no scripted key; an overlay that read one would put every later move out of step");
    }

    // REGRESSION: a scripted run that re-opens a FINISHED book prints the ending frame - controls bar and all - and
    // would then swallow every further key, identically, forever, with exit 0. An interactive player is offered a
    // new book by the campaign loop and is never stranded; a piped one gets no such prompt, so without a word
    // "I have lost" and "this is broken" would look exactly the same.
    [Fact]
    public async Task A_scripted_run_on_a_finished_book_says_it_is_finished()
    {
        // Seed 8 is the short campaign that ends caught.
        var (db, keys) = _books.Book("finished");

        // Re-open the finished book on the scripted path (the test host's stdin is redirected).
        var (exit, output, _) = await ConsoleCapture.RunAsync(() => PlayVerb.RunAsync(keys, "play", db));

        exit.Should().Be(ExitCodes.Ok);
        output.Should().Contain("This book is finished",
            "a scripted run gets no new-book prompt, so it must be TOLD the book is over rather than left guessing");
    }

    // Drive a REAL store past the Cartographer's 15-ink threshold, then leave the run unfinished so `play` will resume
    // it and enter its loop. Seed 48, which owns the lens early and plays on long after it, under the name `play` gives a
    // player who names nobody.
    internal static int DriveUntilTheLensIsOwned(string db, KeystoreSelector.KeystoreChoice keys)
    {
        using var store = StoreComposition.Open(db, keys.Provider, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        var campaign = TestCampaign.StartOn(store, seed: 48, name: GameRules.DefaultScribeName);

        campaign.PlayUntil(s => s.Scribe.LensesPurchased.Contains(LensName.Cartographer, StringComparer.Ordinal))
            .Should().BeTrue("the harness must reach the unlock, or every assertion built on it is vacuous");
        campaign.Engine.IsOver.Should().BeFalse("the run must be UNFINISHED so `play` resumes into its loop");
        return campaign.State.Turn;
    }

    private static async Task<int> PlayScriptAsync(string db, KeystoreSelector.KeystoreChoice keys, string script) =>
        (await ConsoleCapture.RunAsync(() => PlayVerb.RunAsync(keys, "play", db), input: script)).Exit;

    internal static CampaignState Fold(string db, KeystoreSelector.KeystoreChoice keys)
    {
        using var store = StoreComposition.Open(db, keys.Provider, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        var state = new CampaignState(EventRegistry.PostRebinding());
        new Replayer(store).Rebuild(state);
        return state;
    }
}

// The saves ScriptedPlayTests script, built side by side: two identical unfinished seed-48 saves past the Cartographer's
// unlock (one pressed the overlay keys, one not), and a finished seed-8 book.
public sealed class ScriptBooks : Bookshelf
{
    private readonly Dictionary<string, KeystoreSelector.KeystoreChoice> _keys = new(StringComparer.Ordinal);

    public ScriptBooks()
    {
        foreach (var name in new[] { "owned", "twin", "finished" })
            _keys[name] = TestKeys.RevocableChoice();

        Add("owned", db => Task.FromResult(TurnBeforeTheScript = ScriptedPlayTests.DriveUntilTheLensIsOwned(db, _keys["owned"])));
        Add("twin", db => Task.FromResult(ScriptedPlayTests.DriveUntilTheLensIsOwned(db, _keys["twin"])));
        Add("finished", db => Played(args => PlayVerb.RunAsync(_keys["finished"], args), db, 8));
    }

    // The turn both unfinished saves stand at before a script plays them.
    internal int TurnBeforeTheScript { get; private set; }

    internal (string Db, KeystoreSelector.KeystoreChoice Keys) Book(string name) => (PathOf(name), _keys[name]);
}
