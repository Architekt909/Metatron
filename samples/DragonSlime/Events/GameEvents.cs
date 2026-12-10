using System.Text.Json;
using System.Text.Json.Serialization;
using Metatron;
using Metatron.Serialization;

namespace DragonSlime.Events;

/*
  GameEvents — the on-the-wire vocabulary of a session: the event kinds and their JSON payload shapes.

  Two rules from Metatron's conventions shape everything here:

   1. The granularity law (ADR-0001/0023): a payload carries semantic state and the resolved outcome only
      — never UI or flavor text. The chatty one-liners you see on screen ("the slime jiggles.") live in
      FlavorBank and are never written here. That keeps payloads small, keeps goldens stable, and lets
      replay re-pick flavor freely while the numbers (which come from the log) stay identical.

   2. Log the resolved outcome, not just the action. `hero.acted` records the damage/crit it produced, not
      only the button pressed. So the fold (GameProjection) recomputes nothing random: it just reads what
      happened. The past is what the log says happened.

  slime.spawned.v2 is the successor of slime.spawned: a published kind is forever, so a changed shape gets a suffixed
  successor kind and an upcaster (Metatron ADR-0010), never a rename.
*/
internal static class GameEventKind
{
    internal const string GameStarted = "game.started";

    // The spawn kind with the slime's difficulty.
    internal const string SlimeSpawnedV2 = "slime.spawned.v2";

    // The first spawn kind, retired by slime.spawned.v2. A published kind is forever, so it is still a kind.
    internal const string SlimeSpawned = "slime.spawned";

    internal const string HeroActed = "hero.acted";
    internal const string SlimeActed = "slime.acted";
    internal const string HeroLeveled = "hero.leveled";
    internal const string ScoreChanged = "score.changed";
    internal const string HeroDied = "hero.died";

    // Every event in this sample is schema version 1.
    internal const int SchemaVersion = 1;
}

// The hero's three moves. An enum (not a bare string) so the compiler guards the fold's switch. Serialized
// as its name ("Attack"/"Crit"/"Potion") via the string-enum converter — readable and byte-stable.
[JsonConverter(typeof(JsonStringEnumConverter<HeroAction>))]
internal enum HeroAction
{
    Attack,
    Crit,
    Potion,
}

// How hard a slime is, stored by its name. The members start at 1, so a payload without a difficulty reads as 0,
// which names no member.
[JsonConverter(typeof(JsonStringEnumConverter<SlimeDifficulty>))]
internal enum SlimeDifficulty
{
    Easy = 1,
    Normal = 2,
    Hard = 3,
}

// ---- Payloads. Each property is named in camelCase by [JsonPropertyName], matching the conventions. ----

internal sealed record GameStartedPayload(
    [property: JsonPropertyName("seed")] ulong Seed,
    [property: JsonPropertyName("heroName")] string HeroName) : IEvent;

// slime.spawned.v2: the slime's level, its HP and its difficulty.
internal sealed record SlimeSpawnedPayload(
    [property: JsonPropertyName("slimeLevel")] int SlimeLevel,
    [property: JsonPropertyName("hp")] int Hp,
    [property: JsonPropertyName("difficulty")] SlimeDifficulty Difficulty) : IEvent;

// slime.spawned, the first shape. It has no variant member, so System.Text.Json skips the variant a stored one
// carries (GameJsonContext sets no UnmappedMemberHandling).
internal sealed record SlimeSpawnedV1Payload(
    [property: JsonPropertyName("slimeLevel")] int SlimeLevel,
    [property: JsonPropertyName("hp")] int Hp) : IEvent;

// roll is the resolved 0.85-1.00 attack roll (0 for a potion). damage is dealt to the slime (0 for a
// potion). crit is true only on a successful critical strike. dodged/mitigated are part of the published
// shape but pertain to incoming hits, so for the hero's own offense they are always false — kept for
// schema symmetry with slime.acted and documented rather than silently dropped.
internal sealed record HeroActedPayload(
    [property: JsonPropertyName("action")] HeroAction Action,
    [property: JsonPropertyName("roll")] double Roll,
    [property: JsonPropertyName("damage")] int Damage,
    [property: JsonPropertyName("crit")] bool Crit,
    [property: JsonPropertyName("dodged")] bool Dodged,
    [property: JsonPropertyName("mitigated")] bool Mitigated) : IEvent;

// hit = the slime's swing connected (before the hero's defense). dodgedByHero = the hero fully evaded.
// mitigated = the level-up surge soaked half. damage = what actually landed on the hero (0 if dodged).
internal sealed record SlimeActedPayload(
    [property: JsonPropertyName("hit")] bool Hit,
    [property: JsonPropertyName("damage")] int Damage,
    [property: JsonPropertyName("dodgedByHero")] bool DodgedByHero,
    [property: JsonPropertyName("mitigated")] bool Mitigated) : IEvent;

internal sealed record HeroLeveledPayload(
    [property: JsonPropertyName("newLevel")] int NewLevel,
    [property: JsonPropertyName("newMaxHp")] int NewMaxHp) : IEvent;

// streak rides beside {delta,total}: logging the resolved no-damage streak means the fold sets it directly and
// can never drift from the engine that computed the multiplier.
internal sealed record ScoreChangedPayload(
    [property: JsonPropertyName("delta")] long Delta,
    [property: JsonPropertyName("total")] long Total,
    [property: JsonPropertyName("streak")] int Streak) : IEvent;

internal sealed record HeroDiedPayload(
    [property: JsonPropertyName("finalLevel")] int FinalLevel,
    [property: JsonPropertyName("finalScore")] long FinalScore,
    [property: JsonPropertyName("slimesDefeated")] int SlimesDefeated) : IEvent;

/*
  Source-generated JSON context. WHY source-gen instead of plain reflection:
    * Trim/AOT-safe — the same discipline Metatron's own core teaches (adoption-surface spec).
    * A stable, declared property order — reflection can reorder; a stable order is what keeps the NDJSON
      traces byte-identical across runtimes, which the cross-platform goldens depend on.
  The context keeps default options, as Freeze(context) requires: the camelCase names come from [JsonPropertyName]
  on each payload property, not from a naming policy.
*/
[JsonSerializable(typeof(GameStartedPayload))]
[JsonSerializable(typeof(SlimeSpawnedPayload))]
[JsonSerializable(typeof(SlimeSpawnedV1Payload))]
[JsonSerializable(typeof(HeroActedPayload))]
[JsonSerializable(typeof(SlimeActedPayload))]
[JsonSerializable(typeof(HeroLeveledPayload))]
[JsonSerializable(typeof(ScoreChangedPayload))]
[JsonSerializable(typeof(HeroDiedPayload))]
internal sealed partial class GameJsonContext : JsonSerializerContext
{
}

// Write and Read go through GameEventRegistry.Serializer. Read throws a FormatException naming the kind and the
// sequence when it cannot read a payload.
internal static class GamePayloads
{
    // The payload's kind and its JSON. A retired shape has no kind to write, so KindOf throws InvalidOperationException.
    internal static (string Kind, string Json) Write(IEvent payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var serializer = GameEventRegistry.Serializer;
        return (serializer.KindOf(payload), serializer.SerializePayload(payload));
    }

    // The envelope's payload in its current shape, or a RawUnknownEvent for a kind the game does not know.
    internal static IEvent Read(EventEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        IEvent payload;
        try
        {
            payload = GameEventRegistry.Serializer.DeserializePayload(envelope.Kind, envelope.Payload);
        }
        catch (JsonException ex)
        {
            // Translate the vendor parser error into a domain error the read path can report cleanly.
            throw new FormatException($"Malformed {envelope.Kind} payload at sequence {envelope.Sequence}: {ex.Message}", ex);
        }

        return payload switch
        {
            // The serializer returns a RawUnknownEvent for a known kind whose payload is the JSON literal null or the
            // crypto-shredded marker.
            RawUnknownEvent when GameEventRegistry.Knows(envelope.Kind) =>
                throw new FormatException($"The {envelope.Kind} payload at sequence {envelope.Sequence} is null or shredded."),
            SlimeSpawnedPayload spawn when spawn.SlimeLevel < 1 || spawn.Hp < 1 =>
                throw new FormatException(
                    $"{envelope.Kind} holds a slime of level {spawn.SlimeLevel} with {spawn.Hp} HP; both must be at least 1 (sequence {envelope.Sequence})."),
            SlimeSpawnedPayload spawn when !Enum.IsDefined(spawn.Difficulty) =>
                throw new FormatException(
                    $"{envelope.Kind} holds a difficulty the game does not know: {(int)spawn.Difficulty} (sequence {envelope.Sequence})."),
            _ => payload,
        };
    }

    // Read, for a caller that needs one payload type.
    internal static T Read<T>(EventEnvelope envelope)
        where T : class, IEvent =>
        Read(envelope) as T
            ?? throw new FormatException($"The event at sequence {envelope.Sequence} is {envelope.Kind}, not a {typeof(T).Name}.");
}
