using System.Diagnostics.CodeAnalysis;
using InkAndEcho.Events;

namespace InkAndEcho.Tests;

/*
  The two frozen editions (pre-/post-Rebinding). These prove: both freeze with FULL source-gen coverage (a
  missing [JsonSerializable] would throw here), the write editions stamp the right kind, a v2 move round-trips,
  and — the Rebinding payoff — an OLD v1 move upcasts to the current v2 shape on read, with `facing` backfilled
  from the delta. SerializePayload/DeserializePayload carry trim/AOT attributes; this assembly isn't trimmed,
  and the attribute is localized to these test methods.
*/
public sealed class EventRegistryTests
{
    [Fact]
    public void Both_editions_freeze_with_full_source_gen_coverage()
    {
        // Freeze validates that GameJsonContext covers every registered kind; a gap throws. No throw == covered.
        var pre = () => EventRegistry.PreRebinding();
        var post = () => EventRegistry.PostRebinding();
        pre.Should().NotThrow();
        post.Should().NotThrow();
    }

    [Fact]
    public void Pre_rebinding_writes_the_v1_move_kind()
    {
        var serializer = EventRegistry.PreRebinding();
        serializer.KindOf(new ScribeMovedV1(Turn: 5, Dx: 1, Dy: 0)).Should().Be(GameEventKind.ScribeMoved);
    }

    [Fact]
    public void Post_rebinding_writes_the_v2_move_kind()
    {
        var serializer = EventRegistry.PostRebinding();
        serializer.KindOf(new ScribeMovedV2(Turn: 5, Dx: 1, Dy: 0, Facing: Facing.East))
            .Should().Be(GameEventKind.ScribeMovedV2);
    }

    [Fact]
    [SuppressMessage("Trimming", "IL2026", Justification = "Sample is not trimmed/AOT; payloads use the source-gen GameJsonContext, so the reflective path is never taken.")]
    [SuppressMessage("AOT", "IL3050", Justification = "Sample is not trimmed/AOT; payloads use the source-gen GameJsonContext.")]
    public void A_v2_move_round_trips_through_the_post_edition()
    {
        var serializer = EventRegistry.PostRebinding();
        var original = new ScribeMovedV2(Turn: 7, Dx: 0, Dy: 1, Facing: Facing.South);

        var json = serializer.SerializePayload(original);
        var readBack = serializer.DeserializePayload(GameEventKind.ScribeMovedV2, json);

        readBack.Should().Be(original);
    }

    [Fact]
    [SuppressMessage("Trimming", "IL2026", Justification = "Sample is not trimmed/AOT; payloads use the source-gen GameJsonContext, so the reflective path is never taken.")]
    [SuppressMessage("AOT", "IL3050", Justification = "Sample is not trimmed/AOT; payloads use the source-gen GameJsonContext.")]
    public void A_v1_move_upcasts_to_v2_on_read_backfilling_facing()
    {
        var serializer = EventRegistry.PostRebinding();

        // A v1 payload exactly as it was stored before the Rebinding — no facing field at all.
        var readBack = serializer.DeserializePayload(GameEventKind.ScribeMoved, """{"turn":4,"dx":-1,"dy":0}""");

        readBack.Should().Be(new ScribeMovedV2(Turn: 4, Dx: -1, Dy: 0, Facing: Facing.West));
    }

    [Fact]
    [SuppressMessage("Trimming", "IL2026", Justification = "Sample is not trimmed/AOT; payloads use the source-gen GameJsonContext, so the reflective path is never taken.")]
    [SuppressMessage("AOT", "IL3050", Justification = "Sample is not trimmed/AOT; payloads use the source-gen GameJsonContext.")]
    public void A_spine_event_round_trips()
    {
        var serializer = EventRegistry.PostRebinding();
        var original = new RunStarted(Seed: 12345, ScribeName: "Wren");

        var json = serializer.SerializePayload(original);
        serializer.DeserializePayload(GameEventKind.RunStarted, json).Should().Be(original);
    }
}
