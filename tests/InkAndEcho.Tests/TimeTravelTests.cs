using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Verification;
using Metatron.Projections;

namespace InkAndEcho.Tests;

/*
  TIME TRAVEL, the property the replay and inspect verbs rest on: RebuildEphemeral to a past sequence reconstructs
  EXACTLY the prefix fold to that sequence, so "what did the player see at turn N" is answerable from the encrypted log
  alone - no snapshots, no re-run, no debug prints. Proved at every frame of a real recorded campaign on the encrypted
  store. The verbs' wiring and their errors are ReplayInspectTests' job.

  WHERE THE TIME GOES, and how it is kept cheap without proving less. Each frame is one RebuildEphemeral on the store,
  and most of its cost is fixed per call (a keyed connection per read, a page of decrypts). That call IS the thing
  under test, so every frame still makes it. Two things change:
    * the frames run in parallel. The store is documented safe for concurrent use with one connection per read
      (ADR-0012), and a Replayer holds nothing but its log, so the calls and their answers are the ones a serial loop
      would make. The keystore is TestKeys.Revocable(), a plain unsynchronized Dictionary, and the parallel frames are
      safe on it only because they never write it: the campaign has minted every key before the sweep starts (the chain
      and payload master keys when the store opens, each stream's key-encryption key when its first event is written),
      a shredded stream reads as its tombstone row without asking the keystore, and a Dictionary supports any number
      of concurrent readers while nothing modifies it. A sweep that could mint or revoke a key would need a
      synchronized provider.
    * the reference is ONE fold of the log that records the state at each frame as it passes, instead of a fresh
      fold per frame. That is the same set of equalities: the log is read in ascending sequence order, so the events
      at or below a frame are exactly the prefix the one fold has applied when it reaches that frame, and nothing but
      Apply changes the state between frames (CaptureState only reads).

  THE WHOLE STATE IS COMPARED, as CaptureState's bytes. StateSnapshot() leaves out fields the verbs render from (the
  Echo's cursor and lost spell, the turn watermarks, the position history behind the trail), so a Replayer that
  dropped an event touching only those would pass a snapshot-string comparison.

  Outside the console collection: it drives the engine on a store and a keystore it built itself, and touches no
  Console stream.
*/
public sealed class TimeTravelTests
{
    [Fact]
    [Trait("Category", "Release")] // 72 s on the Mac, suite of 2026-11-09
    public void Time_travel_to_every_frame_equals_the_prefix_fold_to_that_sequence()
    {
        using var temp = new TempDir();
        using var store = StoreComposition.Open(
            temp.PathTo("book.db"), TestKeys.Revocable(), DeterministicProfile.NewClock(), DeterministicProfile.NewIds());

        // The book `play --seed 7 --auto` records: the same engine, bot, seed and serializers, with the shred wired
        // the way the verb wires it. The clock and ids differ from a real session's, and Apply reads neither.
        TestCampaign.StartOn(store, seed: 7, name: GameRules.DefaultScribeName).PlayToTheEnd()
            .Should().BeTrue("the recorded campaign must finish, so its frames span a whole run");

        var all = store.ReadFrom(0);

        // THE production selector, called rather than copied: a test holding its own copy of the frame predicate
        // could keep passing while the command it describes selected something else.
        var frames = FrameBoundaries.Of(all, EventRegistry.PostRebinding());
        frames.Should().NotBeEmpty("a completed auto-campaign records player actions");

        // The reference: one independent pass over the log, capturing the state as each frame's event is applied.
        var frameSet = frames.ToHashSet();
        var expected = new Dictionary<long, byte[]>();
        var folded = new CampaignState(EventRegistry.PostRebinding());
        foreach (var envelope in all)
        {
            folded.Apply(envelope);
            if (frameSet.Contains(envelope.Sequence))
                expected[envelope.Sequence] = folded.CaptureState();
        }

        expected.Should().HaveCount(frames.Count, "every frame is the sequence of an event in the log");

        // What inspect and replay do to render a frame: fold the log to that sequence.
        var replayer = new Replayer(store);
        var mismatches = Sweep.FailuresOf(frames, sequence =>
        {
            var travelled = replayer.RebuildEphemeral(() => new CampaignState(EventRegistry.PostRebinding()), sequence);
            travelled.CaptureState().Should().Equal(expected[sequence],
                "inspecting sequence {0} must show exactly the state the fold reached there, including the fields the"
                + " one-line snapshot leaves out", sequence);
        });

        mismatches.Should().BeEmpty("time travel must agree with the prefix fold at every frame");
    }
}
