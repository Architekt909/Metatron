using Metatron.Serialization;

namespace InkAndEcho.Events;

/*
  EventRegistry — builds the game's TWO frozen serializers, the whole of the Rebinding lesson in one place.

  Why two editions? A published `kind` is forever, so you evolve a shape by adding a kind, not mutating one.
  The book's mid-campaign "Rebinding" does this to the move event:
    * Before the beat, the write edition writes scribe.moved (v1).
    * After the beat, the write edition writes scribe.moved.v2 (adds `facing`), and scribe.moved becomes a
      read-only revision — RegisterRevision makes the retired kind readable but un-writable, so you can never
      accidentally append an old shape again.
  Old chapters written as v1 keep folding forever: an upcaster rewrites each v1 into a v2 on read (never on
  disk), backfilling `facing` from the move delta as a pure function. So the fold and the replay oracle only
  ever see one shape (v2), while the bytes on disk never change — which is exactly what boot's Oath re-verifies
  clean the moment the Rebinding lands.

  Which edition writes is folded from `edition.rebound` on the run stream (see the engine), so a save reopened
  mid-campaign resumes on the correct pen. Reads always use the post-Rebinding serializer — it understands both
  shapes; the pre-Rebinding serializer exists only so that, before the beat, we cannot write v2 by mistake.

  Both editions are frozen over the same source-generated GameJsonContext (trim/AOT-safe), and Freeze validates
  that the context covers every registered kind — a missing [JsonSerializable] fails here, loudly, up front.
*/
internal static class EventRegistry
{
    // The write edition in force before the Rebinding: scribe.moved is the current move shape (v1).
    internal static IEventSerializer PreRebinding() =>
        FreezeSourceGen(RegisterCommon(new EventKindRegistry()
            .RegisterCurrent<ScribeMovedV1>(GameEventKind.ScribeMoved)));

    // The edition in force after the Rebinding, and the one used for all reads: scribe.moved.v2 is current,
    // scribe.moved (v1) is a read-only revision, and the upcaster backfills `facing` from the delta.
    internal static IEventSerializer PostRebinding() =>
        FreezeSourceGen(RegisterCommon(new EventKindRegistry()
            .RegisterCurrent<ScribeMovedV2>(GameEventKind.ScribeMovedV2)
            .RegisterRevision<ScribeMovedV1>(GameEventKind.ScribeMoved)
            .RegisterUpcaster<ScribeMovedV1, ScribeMovedV2>(
                v1 => new ScribeMovedV2(v1.Turn, v1.Dx, v1.Dy, Facing.FromDelta(v1.Dx, v1.Dy)))));

    /*
      Freeze over the source-generated context. Freeze(GameJsonContext.Default) checks that the context covers every
      registered kind, current and revision, and throws naming the gap if a [JsonSerializable] is missing (ADR-0055).
      The serializer it returns resolves types through the source-generated metadata, with no runtime reflection. The
      payloads stay camelCase because each property names itself with [JsonPropertyName].
    */
    private static IEventSerializer FreezeSourceGen(EventKindRegistry registry) =>
        registry.Freeze(GameJsonContext.Default);

    // Every kind both editions share (everything except the scribe.moved family, which the callers wire).
    private static EventKindRegistry RegisterCommon(EventKindRegistry r) =>
        r.RegisterCurrent<RunStarted>(GameEventKind.RunStarted)
            .RegisterCurrent<ChapterEntered>(GameEventKind.ChapterEntered)
            .RegisterCurrent<ChapterCompleted>(GameEventKind.ChapterCompleted)
            .RegisterCurrent<ChapterShredded>(GameEventKind.ChapterShredded)
            .RegisterCurrent<LensPurchased>(GameEventKind.LensPurchased)
            .RegisterCurrent<EditionRebound>(GameEventKind.EditionRebound)
            .RegisterCurrent<VaultRestored>(GameEventKind.VaultRestored)
            .RegisterCurrent<RunEnded>(GameEventKind.RunEnded)
            .RegisterCurrent<ChapterBound>(GameEventKind.ChapterBound)
            .RegisterCurrent<ScribeUnlocked>(GameEventKind.ScribeUnlocked)
            .RegisterCurrent<ScribeTook>(GameEventKind.ScribeTook)
            .RegisterCurrent<ScribePressed>(GameEventKind.ScribePressed)
            .RegisterCurrent<ScribeDescended>(GameEventKind.ScribeDescended)
            .RegisterCurrent<DoorOpened>(GameEventKind.DoorOpened)
            .RegisterCurrent<PlatePressed>(GameEventKind.PlatePressed)
            .RegisterCurrent<GateMoved>(GameEventKind.GateMoved)
            .RegisterCurrent<EchoActed>(GameEventKind.EchoActed)
            // Retired, yet registered as current, so this registry would still write it. RegisterRevision cannot
            // hold it: Freeze validates that every revision upcasts to a current type, and echo.drifted has no
            // successor shape (echo.lost replaced the behaviour, not the event). So "never written" is kept by
            // the engine, which appends no EchoDrifted, and ShredLostTests asserts a run carries none.
            .RegisterCurrent<EchoDrifted>(GameEventKind.EchoDrifted)
            .RegisterCurrent<EchoStalled>(GameEventKind.EchoStalled)
            .RegisterCurrent<EchoLost>(GameEventKind.EchoLost)
            .RegisterCurrent<ParadoxBloomed>(GameEventKind.ParadoxBloomed);
}
