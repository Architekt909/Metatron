using Metatron.Serialization;

namespace DragonSlime.Events;

/*
  GameEventRegistry: a frozen serializer over Metatron's EventKindRegistry (ADR-0010), with the kinds registered below.
  Each current kind maps to its payload type. slime.spawned is a read-only revision: it reads into
  SlimeSpawnedV1Payload, an upcaster turns that into the current SlimeSpawnedPayload, and the registry refuses to
  write it.
*/
internal static class GameEventRegistry
{
    private static readonly EventKindRegistry Registry = new EventKindRegistry()
        .RegisterCurrent<GameStartedPayload>(GameEventKind.GameStarted)
        .RegisterCurrent<SlimeSpawnedPayload>(GameEventKind.SlimeSpawnedV2)
        .RegisterRevision<SlimeSpawnedV1Payload>(GameEventKind.SlimeSpawned)
        // v1 reads as Normal.
        .RegisterUpcaster<SlimeSpawnedV1Payload, SlimeSpawnedPayload>(
            v1 => new SlimeSpawnedPayload(v1.SlimeLevel, v1.Hp, SlimeDifficulty.Normal))
        .RegisterCurrent<HeroActedPayload>(GameEventKind.HeroActed)
        .RegisterCurrent<SlimeActedPayload>(GameEventKind.SlimeActed)
        .RegisterCurrent<HeroLeveledPayload>(GameEventKind.HeroLeveled)
        .RegisterCurrent<ScoreChangedPayload>(GameEventKind.ScoreChanged)
        .RegisterCurrent<HeroDiedPayload>(GameEventKind.HeroDied);

    // Frozen once, after Registry is wired: a static initializer runs in textual order.
    internal static IEventSerializer Serializer { get; } = Freeze(Registry);

    // True for every kind Registry maps, current or revision.
    internal static bool Knows(string kind) => Registry.TryGetType(kind, out _);

    /*
      Freeze(GameJsonContext.Default) checks that the context covers every registered type, current and revision, and
      throws naming the gap. The serializer resolves types through the source-generated metadata, and the payloads stay
      camelCase because each property names itself with [JsonPropertyName].
    */
    private static IEventSerializer Freeze(EventKindRegistry registry) => registry.Freeze(GameJsonContext.Default);
}
