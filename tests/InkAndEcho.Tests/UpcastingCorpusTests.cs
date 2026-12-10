using System.Diagnostics.CodeAnalysis;
using InkAndEcho.Events;
using Metatron.Testing;

namespace InkAndEcho.Tests;

/*
  A committed corpus of OLD (v1) move payloads, exactly as they'd sit in a pre-Rebinding save, each with the
  current (v2) shape it must upcast to. UpcastingFixture.AssertAll runs every case through the post-Rebinding
  serializer and throws one aggregated report on any mismatch — a regression net that fails the build if the
  upcaster ever stops backfilling facing correctly, or a future evolution breaks an old payload. This is the
  discipline ADR-0010 asks every evolving consumer to keep.
*/
public sealed class UpcastingCorpusTests
{
    [Fact]
    [SuppressMessage("Trimming", "IL2026", Justification = "Sample is not trimmed/AOT; payloads use the source-gen GameJsonContext, so the reflective path is never taken.")]
    [SuppressMessage("AOT", "IL3050", Justification = "Sample is not trimmed/AOT; payloads use the source-gen GameJsonContext.")]
    public void Every_committed_v1_move_upcasts_to_the_current_shape()
    {
        var serializer = EventRegistry.PostRebinding();

        var corpus = new[]
        {
            V1Move("""{"turn":1,"dx":0,"dy":-1}""", new ScribeMovedV2(1, 0, -1, Facing.North)),
            V1Move("""{"turn":2,"dx":1,"dy":0}""", new ScribeMovedV2(2, 1, 0, Facing.East)),
            V1Move("""{"turn":3,"dx":0,"dy":1}""", new ScribeMovedV2(3, 0, 1, Facing.South)),
            V1Move("""{"turn":4,"dx":-1,"dy":0}""", new ScribeMovedV2(4, -1, 0, Facing.West)),
            // A Wait: zero delta upcasts to facing "none" (there was no step to face).
            V1Move("""{"turn":5,"dx":0,"dy":0}""", new ScribeMovedV2(5, 0, 0, Facing.None)),
            // A payload already in the current shape reads back unchanged (the chain is a no-op once current).
            new UpcastExpectation
            {
                Kind = GameEventKind.ScribeMovedV2,
                PayloadJson = """{"turn":9,"dx":1,"dy":0,"facing":"east"}""",
                Expected = new ScribeMovedV2(9, 1, 0, Facing.East),
            },
        };

        var assertAll = () => UpcastingFixture.AssertAll(serializer, corpus);
        assertAll.Should().NotThrow();
    }

    private static UpcastExpectation V1Move(string payloadJson, ScribeMovedV2 expected) =>
        new() { Kind = GameEventKind.ScribeMoved, PayloadJson = payloadJson, Expected = expected };
}
