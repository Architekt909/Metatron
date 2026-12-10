using System.Globalization;
using DragonSlime.Engine;
using DragonSlime.Events;
using Metatron;
using Metatron.Projections;

namespace DragonSlime.Projection;

/*
  GameProjection — "the current state of the game is a fold over the events." This is the single most
  important file for the state-machine lesson, so it earns a long comment.

  It implements Metatron's IProjection: Reset() returns to the empty initial state, and Apply(event) folds
  ONE event in. Metatron guarantees events arrive in ascending sequence order, exactly once, so a fold is
  just a left-to-right reduce. There is no setter for "the score" anywhere in the game — the score (and HP,
  level, everything) EXISTS only as the result of replaying the log through this method.

  Two consequences worth internalizing:
    * Loading a save is just folding the stream to the end (Replayer.Rebuild). There is no save format.
    * State as of event sequence N is just folding sequences 1..N (Replayer.RebuildEphemeral). A turn spans
      several events, so a turn's state is the fold through its last event. That is time-travel, and it is free.

  This reducer is pure: it reads the resolved outcomes the engine already wrote (damage, crit, the streak)
  and never draws a random number or reads a clock. All randomness lives in GameEngine. That split is why
  replay is bulletproof — re-folding can't diverge because it makes no decisions. The only math it does is
  deterministic bookkeeping (subtract this damage; this kill is worth this much XP), which is identical on
  every machine.

  Unknown event kinds are ignored (Position still advances). That is forward-compatibility for free: open a
  database written by a newer version of the game with kinds we don't know, and we fold what we understand
  and skip the rest rather than throwing — the same contract Metatron gives with RawUnknownEvent.
*/
internal sealed class GameProjection : IProjection
{
    // Surge only exists for a few turns after a level-up; starting "long ago" means level 1 has no surge.
    private const int NoRecentLevelUp = 999;

    // The empty state is defined once, by Reset() below; the constructor calls it so a fresh instance and a
    // reset instance are always the same code path and can't drift apart.
    internal GameProjection() => Reset();

    public string Name => "dragonslime.game";

    public long Position { get; private set; }

    // ---- Session identity ----
    internal ulong Seed { get; private set; }

    internal string HeroName { get; private set; } = string.Empty;

    // ---- Hero ----
    internal int Level { get; private set; }

    internal long TotalXp { get; private set; }

    internal int CurrentHp { get; private set; }

    internal int MaxHp { get; private set; }

    internal int Potions { get; private set; }

    internal long Score { get; private set; }

    internal int Streak { get; private set; }

    internal int SlimesDefeated { get; private set; }

    internal bool Alive { get; private set; }

    // Turns since the last level-up — drives the decaying dodge/mitigation surge.
    internal int TurnsSinceLevelUp { get; private set; }

    // ApplyHeroActed advances TurnsSinceLevelUp before a slime.acted of the same turn folds, so the slime's next
    // attack rolls at one turn more than the state holds now.
    internal int TurnsSinceLevelUpAtNextAttack => TurnsSinceLevelUp + 1;

    // Did the hero take any damage during the current slime fight? Drives the no-damage streak multiplier;
    // reset to false whenever a fresh slime spawns.
    internal bool TookDamageThisSlime { get; private set; }

    // ---- The slime currently on screen ----
    internal int SlimeLevel { get; private set; }

    internal int SlimeHp { get; private set; }

    internal int SlimeMaxHp { get; private set; }

    internal SlimeDifficulty SlimeDifficulty { get; private set; }

    // Reset and game.started leave SlimeMaxHp 0, and a spawn sets it, so a positive max means a slime has spawned.
    internal bool HasSlime => SlimeMaxHp > 0;

    // XP earned into the current level, and the XP the level spans up to the next one.
    internal long XpIntoLevel => TotalXp - LevelStartXp;

    internal long XpForThisLevel => GameRules.TotalXpToReach(Level + 1) - LevelStartXp;

    // The hero starts at StartingLevel with 0 XP, below that level's TotalXpToReach, so the starting level begins at 0.
    private long LevelStartXp => Level <= GameConstants.StartingLevel ? 0 : GameRules.TotalXpToReach(Level);

    // A new instance holding every field of this one.
    internal GameProjection Copy() => (GameProjection)MemberwiseClone();

    public void Reset()
    {
        Position = 0;
        Seed = 0;
        HeroName = string.Empty;
        Level = GameConstants.StartingLevel;
        TotalXp = 0;
        CurrentHp = 0;
        MaxHp = GameRules.HeroMaxHp(GameConstants.StartingLevel);
        Potions = 0;
        Score = 0;
        Streak = 0;
        SlimesDefeated = 0;
        Alive = true;
        TurnsSinceLevelUp = NoRecentLevelUp;
        TookDamageThisSlime = false;
        SlimeLevel = 0;
        SlimeHp = 0;
        SlimeMaxHp = 0;
        SlimeDifficulty = SlimeDifficulty.Normal;
    }

    public void Apply(EventEnvelope @event)
    {
        ArgumentNullException.ThrowIfNull(@event);

        // Dispatch on the type of the payload GamePayloads.Read returns. Each branch reads the already-resolved
        // outcome and updates state deterministically.
        switch (GamePayloads.Read(@event))
        {
            case GameStartedPayload started:
                ApplyGameStarted(started);
                break;
            case SlimeSpawnedPayload spawned:
                ApplySlimeSpawned(spawned);
                break;
            case HeroActedPayload acted:
                ApplyHeroActed(acted);
                break;
            case SlimeActedPayload slimeActed:
                ApplySlimeActed(slimeActed);
                break;
            case HeroLeveledPayload leveled:
                ApplyHeroLeveled(leveled);
                break;
            case ScoreChangedPayload scored:
                ApplyScoreChanged(scored);
                break;
            case HeroDiedPayload:
                Alive = false;
                break;
            default:
                // Unknown kind (a RawUnknownEvent): fold nothing, but still advance. Forward-compatible by construction.
                break;
        }

        // Position always advances to the folded event's sequence — known kind or not. This is how the
        // projection (and Metatron) tracks "how far have we folded".
        Position = @event.Sequence;
    }

    private void ApplyGameStarted(GameStartedPayload p)
    {
        // Start from the same empty state a fresh instance has (Reset()), then set only what this event
        // carries that Reset() does not already give a new session: identity, a full HP bar, and the
        // starting potions.
        Reset();
        Seed = p.Seed;
        HeroName = p.HeroName;
        CurrentHp = MaxHp;
        Potions = GameConstants.StartingPotions;
    }

    private void ApplySlimeSpawned(SlimeSpawnedPayload p)
    {
        SlimeLevel = p.SlimeLevel;
        SlimeMaxHp = p.Hp;
        SlimeHp = p.Hp;
        SlimeDifficulty = p.Difficulty;
        // A fresh slime: the no-damage clock for this fight starts clean.
        TookDamageThisSlime = false;
    }

    private void ApplyHeroActed(HeroActedPayload p)
    {
        // A turn passed; the level-up surge decays one more step.
        TurnsSinceLevelUp++;

        if (p.Action == HeroAction.Potion)
        {
            // Potions heal to full and are consumed. (Guarded so a stray potion at zero can't go negative.)
            CurrentHp = MaxHp;
            Potions = Math.Max(0, Potions - 1);
            return;
        }

        // An attack/crit: apply the resolved damage to the slime.
        SlimeHp -= p.Damage;
        if (SlimeHp <= 0)
        {
            // The slime is defeated. Bookkeeping derived purely from the logged slime level and difficulty: count
            // the kill and award XP. (Score and any level-up arrive as their own subsequent events.)
            SlimeHp = 0;
            SlimesDefeated++;
            TotalXp += GameRules.KillXp(SlimeLevel, SlimeDifficulty);
        }
    }

    private void ApplySlimeActed(SlimeActedPayload p)
    {
        if (!p.Hit || p.DodgedByHero)
            return; // missed or fully evaded — no damage, streak intact

        CurrentHp -= p.Damage;
        if (CurrentHp < 0)
            CurrentHp = 0;

        if (p.Damage > 0)
        {
            // The hero took a hit: the no-damage streak is broken for both this fight and the multiplier.
            TookDamageThisSlime = true;
            Streak = 0;
        }
    }

    private void ApplyHeroLeveled(HeroLeveledPayload p)
    {
        Level = p.NewLevel;
        MaxHp = p.NewMaxHp;
        // The surge is the reward for leveling: reset the clock so dodge/mitigation spike, then decay.
        TurnsSinceLevelUp = 0;
    }

    private void ApplyScoreChanged(ScoreChangedPayload p)
    {
        Score = p.Total;
        Streak = p.Streak;
    }

    // A deterministic, one-line plain-text dump of the entire folded state. Used two ways: as the equality
    // key for fold-parity (P1) and as the committed golden end-state snapshot. Plain text (not the ANSI HUD)
    // so it diffs cleanly and is identical on every platform.
    internal string StateSnapshot()
    {
        var slime = HasSlime ? SlimeDifficulty.ToString() : "none";

        return string.Create(
            CultureInfo.InvariantCulture,
            $"pos={Position} seed={Seed} hero={HeroName} lvl={Level} xp={TotalXp} hp={CurrentHp}/{MaxHp} " +
            $"potions={Potions} score={Score} streak={Streak} defeated={SlimesDefeated} alive={Alive} " +
            $"surge={TurnsSinceLevelUp} tookDmg={TookDamageThisSlime} " +
            $"slime=L{SlimeLevel}:{SlimeHp}/{SlimeMaxHp}:{slime}");
    }
}
