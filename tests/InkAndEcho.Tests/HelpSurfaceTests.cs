using System.Text.RegularExpressions;
using InkAndEcho.Cli;
using InkAndEcho.Composition;
using MetatronGameKit.Cli;

namespace InkAndEcho.Tests;

/*
  The help surfaces - both help cards, the controls bar under the map and --help - checked against the input layer
  they describe, plus how a verb resolves its colour profile. Pure: each test calls a function and reads its result; none
  swaps or writes a Console stream, so none needs the console collection.
*/
public sealed class HelpSurfaceTests
{
    [Fact]
    [Trait("Category", "Release")] // 63 s on the Mac, suite of 2026-11-09
    public void Every_key_the_help_surfaces_name_does_something()
    {
        // A help surface that names a key the game no longer handles sends a player pressing documented keys that do
        // nothing. This pins the help surfaces (both help cards, the bar under the map, and --help) to the input layer:
        // every key they name that opens no overlay must reach a real outcome, never the unrecognised-key default.
        var surfaces = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["launch card"] = string.Join("\n", HowToPlay.Lines(CardKind.Launch, color: false)),
            ["in-play card"] = string.Join("\n", HowToPlay.Lines(CardKind.InPlay, color: false)),
            ["controls bar"] = InkAndEcho.Rendering.PageRenderer.ControlsBar(color: false),
            ["--help"] = InkAndEchoCli.UsageText,
        };

        using var temp = new TempDir();
        using var store = StoreComposition.Open(temp.PathTo("book.db"), TestKeys.Revocable(), DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        // The final page is the one state where every key has a job: s (a finished chapter exists), w and r (the ending).
        var (engine, state) = EndingsTests.DriveToFinalPage(store, EndingsTests.EscapingNonShredSeed);
        state.FinalPageReached.Should().BeTrue();

        // The check must be able to fail: a key nobody handles lands in the default branch.
        PlayerInput.Map(new InputKey('t', ConsoleKey.T), state, engine.CurrentPage).Should().Be(InputOutcome.Blocked(BlockReason.None));

        foreach (var (surface, text) in surfaces)
        {
            var keys = AdvertisedKeys(text);
            keys.Should().Contain(['s', 'q'], $"the {surface} names shred and quit");
            if (surface != "controls bar")
                keys.Should().Contain(' ', $"the {surface} must name the wait key (a player who cannot find it cannot wait on purpose)");

            foreach (var key in keys.Where(k => !PlayOverlays.IsOverlayKey(k))) // an overlay key opens an overlay, not a turn
            {
                var outcome = PlayerInput.Map(new InputKey(key, ConsoleKey.None), state, engine.CurrentPage);
                outcome.Should().NotBe(InputOutcome.Blocked(BlockReason.None), $"the {surface} names '{key}', so it must do something");
            }
        }
    }

    // The keys a help surface names: in every line that lists controls, each comma / sentence / wide-gap segment
    // that STARTS with a single key ("s shred", "w/r walk-away", "? help", ". descend") or with SPACE.
    private static HashSet<char> AdvertisedKeys(string text)
    {
        var keys = new HashSet<char>();
        var controlLines = text.Split('\n').Where(l => l.Contains("quit", StringComparison.Ordinal)
            || l.Contains("hjkl", StringComparison.Ordinal) || l.Contains("SPACE", StringComparison.Ordinal));
        foreach (var line in controlLines)
        {
            foreach (var segment in Regex.Split(line, @",|\.\s|\s{2,}", RegexOptions.None, TimeSpan.FromSeconds(1)).Select(s => s.Trim()))
            {
                if (segment.StartsWith("space ", StringComparison.OrdinalIgnoreCase))
                {
                    keys.Add(' ');
                    continue;
                }

                var m = Regex.Match(segment, @"^(?<key>[a-z.?])(?:/(?<alt>[a-z]))?\s+[a-z]", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, TimeSpan.FromSeconds(1));
                if (!m.Success)
                    continue;
                keys.Add(m.Groups["key"].Value[0]);
                if (m.Groups["alt"].Success)
                    keys.Add(m.Groups["alt"].Value[0]);
            }
        }

        return keys;
    }

    [Fact]
    public void The_how_to_play_card_teaches_the_controls_and_objective_with_no_escapes_when_plain()
    {
        var card = string.Join("\n", HowToPlay.Lines(CardKind.Launch, color: false));
        card.Should().Contain("Scribe").And.Contain("stairs").And.Contain("key").And.Contain("Echo");
        card.Should().Contain("arrows or hjkl").And.Contain("ENTER").And.Contain("demo");
        card.Should().NotContain(((char)27).ToString(), "the plain card carries no escape codes");
    }

    [Fact]
    public void Resolve_profile_keeps_color_when_forced_under_a_redirected_stdout()
    {
        // The test host redirects stdout, which is exactly the condition the flag exists to override — so this
        // asserts the real ambient path, not a simulated one. It only READS the process's redirection state and
        // NO_COLOR, which no test in this suite sets.
        var forced = InkAndEchoCli.ResolveProfile(new CommandLine(["play", "--force-color"], InkAndEchoCli.ValueFlags));
        forced.UseColor.Should().BeTrue();
        forced.ClearScreen.Should().BeFalse();

        var plain = InkAndEchoCli.ResolveProfile(new CommandLine(["play"], InkAndEchoCli.ValueFlags));
        plain.UseColor.Should().BeFalse();
    }
}
