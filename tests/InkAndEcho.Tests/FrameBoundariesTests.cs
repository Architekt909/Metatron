using System.Runtime.CompilerServices;
using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Verification;
using Metatron;
using Metatron.Projections;
using Metatron.Security;
using Metatron.Serialization;
using Metatron.Testing;

namespace InkAndEcho.Tests;

/*
  WHICH SEQUENCES ARE FRAMES.

  THE DEFECT GUARDED AGAINST: selecting frames at each `scribe.*` event, which is BEFORE that turn's Echo replies,
  would show the Echo one move short of where the live screen showed it. The rule is the turn's LAST event.

  Inferring turns from kind and order fails several of these, because a single turn writes as many `scribe.*`
  events as its action needs (the stairs write a move AND a descent) and no set of kinds separates "starts a batch"
  from "continues one". That is why the rule asks the projection which turn an event belongs to.

  Most of them drive HAND-BUILT logs rather than a campaign, deliberately: the rule is about turns and ORDER, and a
  hand-built log states the exact shape under test (a dormant turn, a double-draw turn, a crash mid-turn) in three
  lines, where finding that shape inside a real campaign is luck. The two that DO drive the engine are the ones
  whose point is that the rule survives contact with it.
*/
public sealed class FrameBoundariesTests
{
    [Fact]
    public void The_selector_is_the_only_definition_of_a_frame()
    {
        // A GATE, not a tautology: a predicate hand-copied into this suite and into the replay command would let
        // the golden keep passing while the command selected something else. Any file that grows its own copy fails
        // here, including a file nobody has written yet.
        //
        // Two spellings. The current rule reads each event's turn through the fold's own switch, so a copy of it
        // calls that switch; the needle is built with nameof so a rename carries it along, and so this file's own
        // source does not match it. The retired rule (keying frames on `scribe.*` kinds) is the defect this suite
        // exists for, so a copy of that is refused too.
        var currentRule = nameof(CampaignState) + "." + nameof(CampaignState.TurnOf) + "(";
        const string retiredRule = "StartsWith(\"scribe.\"";
        var root = RepoRoot();
        var owner = Path.Combine("samples", "InkAndEcho", "Verification", "FrameBoundaries.cs");

        // The gate is only as good as its needle: if the rule is rewritten so FrameBoundaries.cs no longer calls the
        // switch, every copy would pass unseen. So that file must still match.
        File.ReadAllText(Path.Combine(root, owner)).Should().Contain(currentRule,
            "the needle must still describe the rule {0} implements, or this gate checks nothing", owner);

        var copies = new List<string>();
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file);
            if (relative.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || relative.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || string.Equals(relative, owner, StringComparison.Ordinal))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            if (text.Contains(currentRule, StringComparison.Ordinal) || text.Contains(retiredRule, StringComparison.Ordinal))
                copies.Add(relative);
        }

        copies.Should().BeEmpty(
            "selecting frames belongs to {0} alone; a second copy drifts from it silently", owner);
    }

    [Fact]
    public void A_turn_that_draws_twice_is_still_one_frame()
    {
        // Taking the stairs writes a move AND a descent in the same turn: a rule keyed on `scribe.*` events would
        // draw it as two frames.
        var log = Log(
            (new RunStarted(8, "Scribe"), Streams.Run),
            (new ScribeMovedV2(1, 0, -1, "north"), Streams.Chapter(1)),
            (new ScribeDescended(1, 2), Streams.Chapter(1)),
            (new EchoActed(1, 1, 3, 4), Streams.Echo),
            (new ScribeMovedV2(2, 1, 0, "east"), Streams.Chapter(2)),
            (new EchoActed(2, 2, 3, 5), Streams.Echo));

        FrameBoundaries.Of(log, Serializer).Should().Equal([4L, 6L],
            "a turn is one frame however many events the player's own action wrote, and the frame is the Echo's reply");
    }

    [Fact]
    public void A_turn_before_the_echo_wakes_still_has_a_frame()
    {
        // The Echo is dormant for the first twelve turns and writes NOTHING, so those groups end on the player's
        // own move. A rule that searched forward for an Echo close would draw a future state here, or nothing.
        var log = Log(
            (new RunStarted(8, "Scribe"), Streams.Run),
            (new ScribeMovedV2(1, 0, -1, "north"), Streams.Chapter(1)),
            (new ScribeMovedV2(2, 0, -1, "north"), Streams.Chapter(1)));

        FrameBoundaries.Of(log, Serializer).Should().Equal([2L, 3L],
            "two dormant turns are two frames, each folded to the player's own move");
    }

    [Fact]
    public void A_catch_draws_the_turn_and_then_the_death()
    {
        // The catch check appends run.ended AFTER the Echo's close, in the same turn. Both frames are wanted: the
        // turn as it ended, then the death screen, which is the last thing live play draws.
        var log = Log(
            (new ScribeMovedV2(1, 0, -1, "north"), Streams.Chapter(1)),
            (new EchoActed(1, 1, 3, 4), Streams.Echo),
            (new RunEnded(1, "caught"), Streams.Run));

        FrameBoundaries.Of(log, Serializer).Should().Equal([2L, 3L],
            "the ending is a frame of its own, so the death is never folded away into the turn that caused it");
    }

    [Fact]
    public void An_interrupted_last_turn_is_still_a_frame()
    {
        // A real on-disk state (CrashRecoveryTests drives it): the process died between the player's batch and the
        // Echo's reply. The group closes at end-of-log rather than waiting for an event that never arrives.
        var log = Log(
            (new ScribeMovedV2(1, 0, -1, "north"), Streams.Chapter(1)),
            (new EchoActed(1, 1, 3, 4), Streams.Echo),
            (new ScribeMovedV2(2, 0, -1, "north"), Streams.Chapter(1)));

        FrameBoundaries.Of(log, Serializer).Should().Equal([2L, 3L],
            "the unfinished turn is still the last thing that happened, so it is still the last frame");
    }

    [Fact]
    public void A_shredded_chapter_still_marks_its_frames()
    {
        // The tombstone law comes FIRST, before any typed read, so a crypto-shredded chapter cannot throw here. A
        // shred destroys the CHAPTER's streams and never the run or echo streams, so the Echo's replies stay
        // readable - and since a turn's last event IS its reply, the selection is unchanged by the erasure.
        var readable = Log(
            (new ScribeMovedV2(1, 0, -1, "north"), Streams.Chapter(1)),
            (new EchoActed(1, 1, 3, 4), Streams.Echo),
            (new ScribeMovedV2(2, 0, -1, "north"), Streams.Chapter(1)),
            (new EchoActed(2, 2, 3, 5), Streams.Echo));
        var shredded = readable
            .Select(e => string.Equals(e.StreamId, Streams.Chapter(1), StringComparison.Ordinal)
                ? e with { Payload = ShreddedPayload.Json }
                : e)
            .ToList();

        var before = FrameBoundaries.Of(readable, Serializer);
        var after = FrameBoundaries.Of(shredded, Serializer);

        before.Should().Equal([2L, 4L], "readable: each turn's frame is the Echo's reply to it");
        // THE SHIFT GOES FORWARD, not back: a tombstoned move cannot OPEN its turn's group, so it extends the
        // previous one, and turn 1's frame moves from seq 2 (its Echo's reply) forward to seq 3 (turn 2's tombstoned
        // move). Both fold to the same screen, because the fold skips a tombstone too.
        after.Should().Equal([3L, 4L],
            "a tombstone extends the open group instead of opening its own, so the earlier turn's frame moves"
            + " FORWARD onto it - and both sequences fold to the same state");
        after[^1].Should().Be(before[^1], "the last frame is the last event either way");
    }

    [Fact]
    public void A_shred_that_erases_the_dormant_turns_collapses_them()
    {
        // A CASE THAT LOOKS IMPOSSIBLE AND IS NOT (the committed seed-6 fixture has it): when a shred erases turns
        // that had no Echo reply - the dormant opening - there
        // is nothing turn-bearing left in them at all, so they collapse into the turn-0 group that chapter.entered
        // opened, and the log genuinely no longer records how many turns happened in there. That is the honest
        // outcome of erasure, and it is why this tier must NOT assert that the frame count survives a shred.
        var log = Log(
            (new ChapterEntered(1, 0), Streams.Run),
            (new ScribeMovedV2(1, 0, -1, "north"), Streams.Chapter(1)),
            (new ScribeMovedV2(2, 0, -1, "north"), Streams.Chapter(1)),
            (new EchoActed(13, 1, 3, 4), Streams.Echo));
        var shredded = log
            .Select(e => string.Equals(e.StreamId, Streams.Chapter(1), StringComparison.Ordinal)
                ? e with { Payload = ShreddedPayload.Json }
                : e)
            .ToList();

        FrameBoundaries.Of(log, Serializer).Should().Equal([1L, 2L, 3L, 4L],
            "readable: the pre-move board, then each dormant turn, then the Echo's first reply");
        FrameBoundaries.Of(shredded, Serializer).Should().Equal([3L, 4L],
            "erased: the two dormant turns leave no turn behind them, so they fold into the opening group and the"
            + " count DROPS - the log cannot report turns whose every trace is gone");
    }

    [Fact]
    public void The_frame_of_a_turn_is_folded_after_the_echo_replied()
    {
        // The one that drives the real engine, and the point of the rule: over a recorded campaign, every frame once
        // the Echo is awake lands on an Echo event. A rule keyed on scribe events would land every one before the
        // Echo's reply, one move short of the live screen.
        var log = RecordedCampaign(seed: 8);
        var all = log.ReadFrom(0);
        var kinds = all.ToDictionary(e => e.Sequence, e => e.Kind);
        var firstEcho = all.First(e => e.Kind.StartsWith("echo.", StringComparison.Ordinal)).Sequence;
        var frames = FrameBoundaries.Of(all, Serializer);

        var awake = frames.Where(f => f >= firstEcho && kinds[f] != GameEventKind.RunEnded).ToList();
        awake.Should().NotBeEmpty("this campaign runs well past the twelve dormant turns");
        awake.Should().OnlyContain(f => kinds[f].StartsWith("echo.", StringComparison.Ordinal),
            "once the Echo is awake, a turn's last event IS its reply - so that is the state the frame renders");
    }

    [Fact]
    public void No_two_frames_render_the_same_turn()
    {
        // The observable consequence of one-frame-per-turn, over a real campaign: fold to every frame and the turn
        // numbers are distinct - except the death frame, which deliberately repeats its turn, because a catch
        // draws the turn and then the death.
        var log = RecordedCampaign(seed: 8);
        var all = log.ReadFrom(0);
        var frames = FrameBoundaries.Of(all, Serializer);
        var replayer = new Replayer(log);

        var turns = frames
            .Select(f => replayer.RebuildEphemeral(() => new CampaignState(EventRegistry.PostRebinding()), f).Turn)
            .ToList();

        var ending = all.Any(e => string.Equals(e.Kind, GameEventKind.RunEnded, StringComparison.Ordinal)) ? 1 : 0;
        turns.Distinct().Should().HaveCount(turns.Count - ending,
            "every frame is a different turn, and only the death frame repeats one");
    }

    private static IEventSerializer Serializer => EventRegistry.PostRebinding();

    // A campaign recorded on an in-memory log, played by the bot until it ends or the guard trips.
    private static IEventLog RecordedCampaign(ulong seed)
    {
        var campaign = TestCampaign.Start(seed);
        campaign.PlayToTheEnd();
        return campaign.Log;
    }

    // A hand-built log of TYPED events, serialized through the same registry the game uses - so a payload here
    // cannot be a shape the real selector would never see.
    private static IReadOnlyList<EventEnvelope> Log(params (IEvent Event, string Stream)[] events)
    {
        var serializer = Serializer;
        var built = new List<EventEnvelope>(events.Length);
        for (var i = 0; i < events.Length; i++)
        {
            built.Add(new EventEnvelope
            {
                Id = $"e{i + 1}",
                Sequence = i + 1,
                OccurredAt = DateTimeOffset.UnixEpoch,
                StreamId = events[i].Stream,
                Kind = serializer.KindOf(events[i].Event),
                Payload = serializer.SerializePayload(events[i].Event),
                SchemaVersion = 1,
            });
        }

        return built;
    }

    private static string RepoRoot([CallerFilePath] string here = "")
    {
        var dir = Path.GetDirectoryName(here)
            ?? throw new InvalidOperationException("No caller source path for FrameBoundariesTests.");
        return Path.GetFullPath(Path.Combine(dir, "..", ".."));
    }
}
