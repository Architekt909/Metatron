using System.Globalization;
using InkAndEcho.Cli;
using InkAndEcho.Composition;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Verification;
using Metatron.Projections;
using MetatronGameKit.Cli;

namespace InkAndEcho.Tests;

/*
  `demo --rite` — the zero-effort path to the Rite of Revocation.

  WHY IT EXISTS: the Rite destroys the key of every chapter scope and leaves every copy — save, vault, backup —
  dark forever. It is the sample's most convincing demonstration, and without this verb it is reachable only by
  playing a whole book by hand, because the bot walks away by default and the ending is only offered at the final
  page.

  WHY IT RUNS AT FULL SPEED is a measurement, stated once in DemoCommand's header (samples/InkAndEcho/Cli/DemoCommand.cs):
  there is no short road to the final page, so the rite run drives the whole book at zero delay. The pinned-seed
  guard below keeps the claim true.

  Outside the console collection: these read the request `demo` makes, or play on a keystore the test hands in, with
  --quiet. The tests that read what the verbs print are RiteWarningTests.
*/
public sealed class DemoRiteTests
{
    [Fact]
    public void The_pinned_rite_seed_still_reaches_the_final_page()
    {
        // The guard on the measurement. A bot tweak that stops this seed reaching the final page would turn
        // `demo --rite` into a long walk to a walk-away, silently - and nothing else in the suite would notice,
        // because no other test drives this seed to its ending.
        var (_, state, terminated) = ReplayParity.CanonicalRun(DemoCommand.RiteSeed, "Auto");

        terminated.Should().BeTrue("an attract run that never ends is not an attract run");
        state.Scribe.Chapter.Should().Be(6, "the Rite is only offered at the final page, which is chapter 6");
        state.FinalPageReached.Should().BeTrue("and the offer is what the rite demo is for");
        state.Scribe.ShreddedChapters.Should().Contain(1,
            "this seed also tears out chapter 1 on the way, so the Rite lands on a book that already lost a page");
    }

    // READ THE REQUEST the verb makes, parsed the way `play` parses it: what `play` sees is the seed, the pace and the
    // switches, not where they sit in the list.
    [Fact]
    public void The_default_demo_is_unchanged()
    {
        var plain = Request(["demo"]);

        plain.Verb.Should().Be("play");
        plain.Positionals.Should().Equal(["book.db"]);
        plain.HasSwitch("--auto").Should().BeTrue("the demo watches the bot play");
        plain.Value("--seed").Should().Be("8", "the plain attract run is the short caught campaign");
        plain.Value("--delay").Should().Be("160", "at a readable pace");
        plain.HasSwitch("--rite").Should().BeFalse("and it walks away rather than taking the Rite");
    }

    [Fact]
    public void The_rite_demo_asks_for_its_own_seed_and_its_own_pace()
    {
        var rite = Request(["demo", "--rite"]);

        rite.Value("--seed").Should().Be(DemoCommand.RiteSeed.ToString(CultureInfo.InvariantCulture));
        rite.Value("--delay").Should().Be("0");
        rite.HasSwitch("--rite").Should().BeTrue("it must actually pass the flag on, or the bot walks away");
    }

    [Fact]
    public void An_explicit_delay_still_wins_on_either_run()
    {
        // The unhappy path worth pinning: a viewer who asks for a pace gets it, rite or not.
        Request(["demo", "--rite", "--delay", "40"]).Value("--delay").Should().Be("40");
        Request(["demo", "--delay", "40"]).Value("--delay").Should().Be("40");
    }

    [Fact]
    [Trait("Category", "Release")] // 279 s on the Mac, suite of 2026-11-09
    public async Task The_attract_rite_reaches_the_final_page_and_revokes()
    {
        // The end-to-end proof, through the play verb on a real encrypted store: 720 turns, the bot takes the Rite,
        // and the recorded outcome is `revoked` rather than `walked-away`. The keystore is handed in and can destroy
        // a key, so this is the leg that proves the wiring on every machine; the other keystore's answer is
        // RiteWarningTests' job. It writes a 720-turn encrypted book in a few seconds, which is why it is not
        // Stress-tagged: both gates skip that category, and this is the only run of the Rite's wiring.
        using var temp = new TempDir();
        var db = temp.PathTo("rite.db");
        var keys = TestKeys.RevocableChoice();

        (await PlayVerb.RunAsync(
            keys, "play", db, "--auto", "--rite", "--seed", DemoCommand.RiteSeed.ToString(CultureInfo.InvariantCulture), "--quiet"))
            .Should().Be(ExitCodes.Ok);

        using var store = StoreComposition.Open(db, keys.Provider, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        var state = new CampaignState(EventRegistry.PostRebinding());
        new Replayer(store).Rebuild(state);
        state.Outcome.Should().Be(RunOutcome.Revoked,
            "the bot took the Rite on a keystore whose keys CAN be destroyed, so the log records the ending that"
            + " destroys them");
    }

    private static CommandLine Request(string[] demoArgs) =>
        new([.. DemoCommand.PlayArgs(new CommandLine(demoArgs, InkAndEchoCli.ValueFlags), "book.db")], InkAndEchoCli.ValueFlags);
}
