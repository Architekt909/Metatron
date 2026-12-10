using DragonSlime.Events;
using DragonSlime.Projection;
using Metatron;

namespace DragonSlime.Rendering;

// The slime's faces, each drawn by SlimeArt. SlimeFaces.For picks a turn's face and never returns Dead.
internal enum SlimeFace
{
    Normal,
    Hit,
    Crit,
    WeakHit,
    HitsYou,
    LowHp,
    Dead,
}

/*
  SlimeFaces: which face the slime shows after a turn. It reads only the turn's events and the state at the end of the
  turn, draws no random number and writes nothing.
*/
internal static class SlimeFaces
{
    // The first rule that applies, in this order:
    //   0. a spawn in the turn: the new slime, Normal;
    //   1. the hero's crit gamble won: Crit;
    //   2. the slime ends the turn below a quarter of its max HP: LowHp;
    //   3. the slime's attack landed (hit and not dodged; a mitigated hit counts): HitsYou;
    //   4. the hero's plain attack did damage: Hit;
    //   5. the hero's crit gamble failed: WeakHit;
    //   6. anything else (a potion, a turn with no events): Normal.
    internal static SlimeFace For(IReadOnlyList<EventEnvelope> turnEvents, GameProjection state)
    {
        ArgumentNullException.ThrowIfNull(turnEvents);
        ArgumentNullException.ThrowIfNull(state);

        HeroActedPayload? hero = null;
        SlimeActedPayload? slime = null;
        foreach (var e in turnEvents)
        {
            switch (GamePayloads.Read(e))
            {
                case SlimeSpawnedPayload:
                    return SlimeFace.Normal;
                case HeroActedPayload acted:
                    hero = acted;
                    break;
                case SlimeActedPayload slimeActed:
                    slime = slimeActed;
                    break;
                default:
                    break;
            }
        }

        if (hero is { Action: HeroAction.Crit, Crit: true })
            return SlimeFace.Crit;
        if (state.HasSlime && IsBelowAQuarter(state.SlimeHp, state.SlimeMaxHp))
            return SlimeFace.LowHp;
        if (slime is { Hit: true, DodgedByHero: false })
            return SlimeFace.HitsYou;
        if (hero is { Action: HeroAction.Attack, Damage: > 0 })
            return SlimeFace.Hit;
        if (hero is { Action: HeroAction.Crit, Crit: false })
            return SlimeFace.WeakHit;
        return SlimeFace.Normal;
    }

    // Strictly below a quarter: hp x 4 < maxHp, in long so the product cannot overflow. At exactly a quarter it is false.
    internal static bool IsBelowAQuarter(int hp, int maxHp) => (long)hp * 4 < maxHp;
}
