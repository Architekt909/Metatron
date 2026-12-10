using System.Globalization;
using System.Text;
using InkAndEcho.Bookbinder;
using InkAndEcho.Cli;
using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Rendering;
using InkAndEcho.Verification;
using Metatron;
using Metatron.Projections;
using Metatron.Testing;
using MetatronGameKit.Composition;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Tests;

/*
  THE SCREEN GOLDEN — the test that asserts what the PLAYER SAW, not what the state became.

  Every other golden here pins data: the event NDJSON and a one-line state snapshot. None of them can see the
  screen, so PageRenderer could be refactored into nonsense and the whole suite would stay green. This one
  rebuilds each frame of a recorded campaign from the encrypted log alone and compares it to a committed
  transcript, character for character.

  PRECISELY WHAT IS PINNED: the render of the state at the END of each recorded turn - the same thing `replay`
  shows, and the same thing the player was looking at (Verification/FrameBoundaries.cs).
  WHAT IS NOT IDENTICAL: the live game draws one frame fewer than this transcript holds. The extra one is the state
  after the final turn, which the live loop never draws because the run ended on it - it draws the ending screen
  instead. Every frame before that lines up, and the Echo's distance and lag read the same figures in both.

  WHY IT CAN EXIST AT ALL, and the point worth teaching (docs/screen-transcript-goldens.md): rendering here is
  a PURE FUNCTION of folded state, so the log does not only record what happened to the state — it records
  what was on the SCREEN. Replay the log and the frames come back exactly, forever. That makes a visual
  regression a plain text diff with a binary answer: no image comparison, no perceptual threshold, no flake.

  WHAT IS PINNED, and why each one matters:
    * seed 8 — deterministic world generation. Also the CHEAP campaign: 42 frames / ~57 KB, where the full
      six-chapter seed 6 is 680 frames and still far too large to commit for what it would additionally
      catch. (That count is GATED by QuotedNumbersTests, which runs the shipped frame selector over seed 6's
      committed trace, so a change to frame selection cannot leave it quietly wrong.)
    * the scribe name — it is player text rendered into the HUD (sanitized at Hud.cs), so an unpinned name
      would rewrite every frame.
    * the clock and id generator — DeterministicProfile's frozen clock and monotonic ids.
    * the terminal profile — resolved PURELY, never detected, so the fixture never depends on whether the
      test host happened to have a console. Plain text on purpose: escape codes would make the diff
      unreadable for exactly the reader this is meant to teach. Colour is covered by PaletteTests.

  RE-BASELINE ONLY DELIBERATELY: METATRON_REBASELINE=1 dotnet test tests/InkAndEcho.Tests
  (scripts/replay-baseline.* does NOT cover the Ink & Echo goldens — the env var is the mechanism.)
*/
public sealed class ScreenTranscriptTests
{
    private const string GoldenName = "inkandecho-seed-8-frames.txt";

    // A FLOOR, not the exact count, so ordinary game tuning does not break the test for no reason. It exists
    // because a transcript built by a broken frame predicate would be EMPTY, and an empty golden compared
    // against empty output passes — the same false-green shape the suite's vacuity floor exists to catch.
    private const int MinimumFrames = 20;

    [Fact]
    [Trait("Category", "Release")] // 12 s on the Mac, suite of 2026-11-09
    public async Task Every_frame_of_the_seed_8_campaign_matches_the_committed_screen_transcript()
    {
        using var temp = new TempDir();
        var db = temp.PathTo("book.db");
        var keys = TestKeys.RevocableChoice();
        (await PlayVerb.RunAsync(keys, "play", db, "--seed", "8", "--name", "Scribe", "--auto", "--quiet"))
            .Should().Be(0, "the seeded auto-campaign must record cleanly before its frames can be rebuilt");

        using var store = StoreComposition.Open(db, keys.Provider, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());

        // THE selector replay uses, called rather than copied — the golden describes the command only if the two
        // cannot disagree.
        var frames = FrameBoundaries.Of(store.ReadFrom(0), EventRegistry.PostRebinding());

        frames.Count.Should().BeGreaterThanOrEqualTo(
            MinimumFrames,
            "a transcript with no frames would compare equal to an empty golden and pass while asserting nothing");

        var transcript = Compose(store, frames);
        GoldenFile.VerifyText(GoldenName, transcript);
    }

    // Rebuilds each frame exactly as `replay` renders it, into one diffable string.
    private static string Compose(IEventLog store, IReadOnlyList<long> frames)
    {
        // Resolved, never Detected: the fixture must not depend on the test host's console state.
        var plain = TerminalProfile.Resolve(noColorFlag: true, quietFlag: false, outputRedirected: true, noColorEnv: false);

        var replayer = new Replayer(store);
        var view = new ReplayView();
        var transcript = new StringBuilder();

        for (var i = 0; i < frames.Count; i++)
        {
            var sequence = frames[i];
            var state = replayer.RebuildEphemeral(() => new CampaignState(EventRegistry.PostRebinding()), sequence);

            // A header per frame. The live `replay` output has no separator — right for a human watching it
            // scroll, wrong for a golden, where the difference is a diff that says "frame 27" instead of
            // "character 41,882". '\n' explicitly, never AppendLine: the fixture is LF on every platform
            // (.gitattributes pins *.txt text eol=lf) and the renderer itself only ever emits '\n'.
            transcript.Append(CultureInfo.InvariantCulture, $"--- frame {i + 1} of {frames.Count} (seq {sequence}) ---\n");
            transcript.Append(PageRenderer.Compose(view.PageFor(state), state, plain));
        }

        return transcript.ToString();
    }

    // REGRESSION: the fading trail bled ACROSS FLOORS. It is drawn from the last Lag turns of position
    // history, and that history is keyed by turn alone - it carries no chapter. So the turns spent on the
    // PREVIOUS floor were painted onto the new one wherever their coordinates happened to be floor there: a
    // ghost trail of somewhere the player had never walked. It shows only where old coordinates land on floor in
    // the new maze, so one descent can show it while another shows nothing.
    //
    // The assertion is the INVARIANT, not a dot count: every trail glyph on a floor must sit on a tile the scribe
    // occupied on THAT floor, after the turn it was entered. On arrival that set is empty, so the frame must carry
    // no trail at all; for the Lag turns after it, every dot must be one of this floor's own footsteps. Counting
    // dots cannot tell a ghost from a legitimate footstep, which is what made this bug survive - and checking only
    // the arrival frame missed the second ghost: the entry turn's own history entry is the OLD floor's stairs tile
    // (ScribeDescended records it), drawn for the twelve turns after every descent.
    //
    // The subject is the renderer, so the log is folded ONCE, in order, and each state is drawn as it passes. The
    // state after an event is the prefix fold time travel returns at that sequence (TimeTravelTests proves the
    // equality on a real store), so these are the frames replay would draw. The log is seed 6's canonical run with
    // its shred applied the way the store applies it (the tombstone transform; RealStoreTests checks the transform
    // against a real store on a shredding seed), which is what `play --seed 6` records.
    [Fact]
    public void No_trail_from_the_previous_floor_is_drawn_on_a_newly_entered_floor()
    {
        // Seed 6 is the long campaign that descends through every chapter, and it shreds chapter 1 on the way.
        var (events, final, terminated) = ReplayParity.CanonicalRun(6, GameRules.DefaultScribeName);
        terminated.Should().BeTrue();
        final.Scribe.ShreddedChapters.Should().NotBeEmpty("the premise: seed 6 shreds, so a torn-out floor is among those checked");
        var log = ReplayParity.TombstoneTransform(events);

        var plain = TerminalProfile.Resolve(noColorFlag: true, quietFlag: false, outputRedirected: true, noColorEnv: false);
        var view = new ReplayView();
        var state = new CampaignState(EventRegistry.PostRebinding());

        // A window opens on each chapter arrival and covers the arrival frame and the Lag turns after it, while the
        // scribe is still on that floor. It closes when the turn passes the Lag, when the floor changes, or at the end
        // of the run - never at an arbitrary event count. A floor that was later torn out reads as tombstones, so the
        // fold cannot see its turns pass: its window is still drawn and checked, but only a readable floor can be held
        // to having shown every one of its first Lag turns.
        int? windowChapter = null;
        var lastTurnChecked = -1;
        var arrivals = 0;
        var fullWindows = 0;
        var checkedFrames = 0;
        foreach (var envelope in log)
        {
            state.Apply(envelope);
            if (string.Equals(envelope.Kind, GameEventKind.ChapterEntered, StringComparison.Ordinal))
            {
                windowChapter = state.Scribe.Chapter;
                lastTurnChecked = -1;
                arrivals++;
            }

            if (windowChapter is null)
                continue;
            if (state.Scribe.Chapter != windowChapter)
            {
                windowChapter = null; // the floor changed before the Lag ran out
                continue;
            }

            if (state.Turn > state.Scribe.ChapterEnteredTurn + GameRules.Lag)
            {
                if (!final.Scribe.ShreddedChapters.Contains(windowChapter.Value))
                {
                    lastTurnChecked.Should().Be(state.Scribe.ChapterEnteredTurn + GameRules.Lag,
                        "every turn of chapter {0}'s first Lag turns must have been checked", windowChapter);
                    fullWindows++;
                }

                windowChapter = null;
                continue;
            }

            AssertNoGhostTrail(PageRenderer.Compose(view.PageFor(state), state, plain), state, windowChapter.Value);
            lastTurnChecked = state.Turn;
            checkedFrames++;
        }

        arrivals.Should().BeGreaterThan(1, "the seed-6 campaign descends through several floors");
        fullWindows.Should().BePositive("at least one floor must be checked through all Lag turns after its arrival");
        checkedFrames.Should().BeGreaterThan(arrivals, "the frames after each arrival must be checked, not only the arrival itself");
    }

    private static void AssertNoGhostTrail(string frame, CampaignState state, int chapter)
    {
        // Strip the HUD panel: it is spliced onto the right of every map row and carries its own prose.
        const char lineFeed = (char)10; // built from the code point: a literal escape here has been eaten by tooling
        var mapRows = frame.Split(lineFeed).Where(l => l.StartsWith('#')).Select(l => l.Split("  ")[0]).ToList();

        var footsteps = new HashSet<Point>();
        for (var turn = state.Scribe.ChapterEnteredTurn + 1; turn < state.Turn; turn++)
        {
            if (state.Scribe.PositionAt(turn) is { } step)
                footsteps.Add(step);
        }

        for (var y = 0; y < mapRows.Count; y++)
        {
            for (var x = 0; x < mapRows[y].Length; x++)
            {
                if (mapRows[y][x] == '.')
                {
                    footsteps.Should().Contain(new Point(x, y),
                        "a trail glyph at ({0},{1}) on chapter {2}, turn {3} must be one of this floor's own footsteps, not a ghost from the previous floor",
                        x, y, chapter, state.Turn);
                }
            }
        }
    }
}
