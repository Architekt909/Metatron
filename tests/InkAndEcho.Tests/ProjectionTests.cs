using System.Diagnostics.CodeAnalysis;
using InkAndEcho.Bookbinder;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using Metatron;
using Metatron.Security;
using Metatron.Serialization;
using MetatronGameKit.Rng;

namespace InkAndEcho.Tests;

/*
  The fold, and above all the TOMBSTONE LAW. A shredded payload is the marker {"metatron.shredded":true} —
  valid JSON that, if deserialized as (say) a move, yields a default-valued record and corrupts the fold. Every
  payload-bearing Apply must check ShreddedPayload.IsShredded FIRST. These tests prove it per kind, and prove
  the shred-equivalence the whole design rests on: folding a shredded chapter's events as tombstones lands on
  the SAME state as folding them live and then excluding them.
*/
public sealed class ProjectionTests
{
    private const ulong Seed = 4242;
    private static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly IEventSerializer _serializer = EventRegistry.PostRebinding();
    private long _seq;

    [Fact]
    public void Move_deltas_fold_into_position()
    {
        var entry = Bindery.Bind(1, new SplitMix64Rng(Seed)).Entry;
        var state = Fold(
            Env(new RunStarted(Seed, "Wren")),
            Env(new ChapterEntered(1, 1)),
            Env(new ScribeMovedV2(2, 1, 0, Facing.East)),
            Env(new ScribeMovedV2(3, 0, 1, Facing.South)));

        state.Scribe.Position.Should().Be(new Point(entry.X + 1, entry.Y + 1));
    }

    [Fact]
    public void A_tombstoned_move_is_skipped_not_folded_as_a_default()
    {
        // THE #1 bug: without the guard, a tombstoned scribe.moved deserializes to ScribeMovedV2(0,0,0) and
        // silently corrupts the position. With it, the event is skipped — position stays put.
        var entry = Bindery.Bind(1, new SplitMix64Rng(Seed)).Entry;
        var state = Fold(
            Env(new RunStarted(Seed, "Wren")),
            Env(new ChapterEntered(1, 1)),
            Tomb(GameEventKind.ScribeMoved));

        state.Scribe.Position.Should().Be(entry);
    }

    [Fact]
    public void A_tombstoned_take_leaves_ink_unchanged()
    {
        var live = Fold(
            Env(new RunStarted(Seed, "Wren")),
            Env(new ChapterEntered(2, 1)),
            Env(new ScribeTook(2, "ink", string.Empty, 5)));
        live.Scribe.Ink.Should().Be(5);

        var tombstoned = Fold(
            Env(new RunStarted(Seed, "Wren")),
            Env(new ChapterEntered(2, 1)),
            Tomb(GameEventKind.ScribeTook));
        tombstoned.Scribe.Ink.Should().Be(0);
    }

    [Fact]
    public void A_tombstoned_door_opened_leaves_the_board_closed()
    {
        var live = Fold(
            Env(new RunStarted(Seed, "Wren")),
            Env(new ChapterEntered(1, 1)),
            Env(new DoorOpened(2, "main", ByEcho: false)));
        live.Board.IsDoorOpen("main").Should().BeTrue();

        var tombstoned = Fold(
            Env(new RunStarted(Seed, "Wren")),
            Env(new ChapterEntered(1, 1)),
            Tomb(GameEventKind.DoorOpened));
        tombstoned.Board.IsDoorOpen("main").Should().BeFalse();
    }

    [Fact]
    public void Ink_grants_aggregate_and_a_shred_excludes_them()
    {
        var state = Fold(
            Env(new RunStarted(Seed, "Wren")),
            Env(new ChapterEntered(2, 1)),
            Env(new ScribeTook(2, "ink", string.Empty, 8)),
            Env(new ChapterCompleted(2, 3)),
            Env(new ChapterEntered(3, 4)));
        state.Scribe.Ink.Should().Be(8);

        var afterShred = Fold(
            Env(new RunStarted(Seed, "Wren")),
            Env(new ChapterEntered(2, 1)),
            Env(new ScribeTook(2, "ink", string.Empty, 8)),
            Env(new ChapterCompleted(2, 3)),
            Env(new ChapterEntered(3, 4)),
            Env(new ChapterShredded(2, 5, 8)));
        afterShred.Scribe.Ink.Should().Be(0);
    }

    [Fact]
    public void Shred_equivalence_live_undo_equals_cold_tombstone_skip()
    {
        // LIVE: chapter 2's ink is recorded, then chapter.shredded(2) excludes it.
        var live = Fold(
            Env(new RunStarted(Seed, "Wren")),
            Env(new ChapterEntered(1, 1)),
            Env(new ScribeTook(2, "key", "main", 0)),
            Env(new ChapterCompleted(1, 3)),
            Env(new ChapterEntered(2, 4)),
            Env(new ScribeTook(5, "ink", string.Empty, 12)),
            Env(new ChapterCompleted(2, 6)),
            Env(new ChapterEntered(3, 7)),
            Env(new ChapterShredded(2, 8, 12)));

        // COLD: chapter 2's events are TOMBSTONES (as they read after a real shred), same shredded marker on run.
        // Reset the sequence counter so both logs number 1..N identically — in the real store the log IS the
        // same, only some payloads are shredded, so their sequences match exactly.
        _seq = 0;
        var cold = Fold(
            Env(new RunStarted(Seed, "Wren")),
            Env(new ChapterEntered(1, 1)),
            Env(new ScribeTook(2, "key", "main", 0)),
            Env(new ChapterCompleted(1, 3)),
            Env(new ChapterEntered(2, 4)),
            Tomb(GameEventKind.ScribeTook),
            Env(new ChapterCompleted(2, 6)),
            Env(new ChapterEntered(3, 7)),
            Env(new ChapterShredded(2, 8, 12)));

        cold.StateSnapshot().Should().Be(live.StateSnapshot());
    }

    [Fact]
    public void The_echo_view_goes_blind_for_a_shredded_chapter()
    {
        var state = Fold(
            Env(new RunStarted(Seed, "Wren")),
            Env(new ChapterEntered(2, 1)),
            Env(new ScribeMovedV2(2, 1, 0, Facing.East)),
            Env(new ChapterCompleted(2, 3)),
            Env(new ChapterEntered(3, 4)));

        // Turn 2's action is known while chapter 2 stands...
        state.Echo.Lookup(2).Should().NotBeNull();

        var afterShred = Fold(
            Env(new RunStarted(Seed, "Wren")),
            Env(new ChapterEntered(2, 1)),
            Env(new ScribeMovedV2(2, 1, 0, Facing.East)),
            Env(new ChapterCompleted(2, 3)),
            Env(new ChapterEntered(3, 4)),
            Env(new ChapterShredded(2, 5, 0)));

        // ...and BLIND once chapter 2 is shredded — the Echo can't replay it, so it goes lost.
        afterShred.Echo.Lookup(2).Should().BeNull();
    }

    private CampaignState Fold(params EventEnvelope[] events)
    {
        var state = new CampaignState(_serializer);
        foreach (var e in events)
            state.Apply(e);
        return state;
    }

    [SuppressMessage("Trimming", "IL2026", Justification = "Sample is not trimmed/AOT; payloads use the source-gen GameJsonContext.")]
    [SuppressMessage("AOT", "IL3050", Justification = "Sample is not trimmed/AOT; payloads use the source-gen GameJsonContext.")]
    private EventEnvelope Env(IEvent payload)
    {
        _seq++;
        return new EventEnvelope
        {
            Id = "e" + _seq.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Sequence = _seq,
            OccurredAt = Epoch,
            StreamId = "s",
            Kind = _serializer.KindOf(payload),
            Payload = _serializer.SerializePayload(payload),
            SchemaVersion = 1,
        };
    }

    // A tombstoned event of `kind`: the payload is the shred marker, exactly as a read of a shredded stream
    // returns it. The fold must recognize it BEFORE trying to deserialize `kind`.
    private EventEnvelope Tomb(string kind)
    {
        _seq++;
        return new EventEnvelope
        {
            Id = "e" + _seq.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Sequence = _seq,
            OccurredAt = Epoch,
            StreamId = "s",
            Kind = kind,
            Payload = ShreddedPayload.Json,
            SchemaVersion = 1,
        };
    }
}
