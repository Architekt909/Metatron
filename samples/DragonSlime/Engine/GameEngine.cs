using DragonSlime.Events;
using DragonSlime.Projection;
using Metatron;

namespace DragonSlime.Engine;

/*
  GameEngine — the ONE authority for "what happens this turn." Both interactive play and the headless
  self-check route every turn through here, so there is no second copy of the rules to drift. This is also
  the only place randomness lives: it draws from a seeded RNG in a fixed order and writes the resolved
  outcome into each event. The projection then just reads those outcomes.

  The flow per turn:
                              +-----------------------------+
        decision (A/C/P) ---> |   resolve hero action       |  draws: roll [, crit gamble]
                              +--------------+--------------+
                                             |
                          slime dead? -------+------- slime alive?
                              |                              |
                   +---------------------+      +-------------------------------+
                   | score (+streak),    |      | resolve slime attack          | draws: hit
                   | level-ups, spawn    |      | [, dodge] [, mitigate]        |
                   +---------------------+      +---------------+---------------+
                                                                 |
                                                          hero HP <= 0?  --> hero.died

  One batch per turn: Start() and PlayTurn() each build their events in a TurnDraft, which folds every event into a
  copy of the live state as it is added, so a decision later in the turn reads the events before it. Commit writes
  the whole draft with one batch append and then folds the envelopes it returned into the live projection.

  causationId: every event of a batch carries the cause its draft was given: the id of the last envelope this
  engine's previous batch returned, or the id given to ResumeFrom, or none on a fresh engine's opening.
  (correlationId = the sessionId, set on every event.)
*/
internal sealed class GameEngine
{
    private readonly IEventWriter _writer;
    private readonly GameProjection _live;
    private readonly DeterministicRng _rng;
    private readonly string _sessionId;
    private readonly ulong _seed;
    private readonly string _heroName;
    private readonly int _maxTurns;

    // The envelopes Commit stored for the most recent Start() or living hero's PlayTurn(); cleared at the top of each.
    private readonly List<EventEnvelope> _lastTurn = [];

    private string? _lastEventId; // the cause of the next batch's events; null on a fresh engine's opening
    private int _turnCount;

    // maxTurns: the turn count at which a living hero dies (the cap in PlayTurn); at least 1.
    internal GameEngine(
        IEventWriter writer,
        GameProjection state,
        DeterministicRng resolveRng,
        string sessionId,
        ulong seed,
        string heroName,
        int maxTurns = GameRules.MaxTurns)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTurns);
        _writer = writer;
        _live = state;
        _rng = resolveRng;
        _sessionId = sessionId;
        _seed = seed;
        _heroName = heroName;
        _maxTurns = maxTurns;
    }

    // The live state: what the caller folded into it, plus every envelope Commit's batch appends returned.
    internal GameProjection State => _live;

    internal bool IsOver => !_live.Alive;

    // The envelopes the batch append returned for the most recent Start() or living hero's PlayTurn(), in order.
    internal IReadOnlyList<EventEnvelope> LastTurnEvents => _lastTurn;

    // Begin a session: record the seed, then spawn the first slime, in one batch.
    internal void Start()
    {
        _lastTurn.Clear();
        var turn = BeginTurn();
        turn.Add(new GameStartedPayload(_seed, _heroName));
        SpawnNextSlime(turn);
        Commit(turn);
    }

    // Resume an interrupted session: this only stores the id it is given, the cause of every event in the next batch.
    internal void ResumeFrom(string lastEventId) => _lastEventId = lastEventId;

    // Resolve one full turn from the hero's decision. No-op once the hero is dead (defensive).
    internal void PlayTurn(HeroAction action)
    {
        if (!_live.Alive)
            return;

        _lastTurn.Clear();
        _turnCount++;
        var turn = BeginTurn();
        ResolveHeroAction(turn, action);

        if (turn.State.SlimeHp <= 0)
            ResolveKill(turn);
        else
            ResolveSlimeAttack(turn);

        // Safety net: guarantee termination even under a mis-tuned ruleset. Should never fire in practice.
        if (_turnCount >= _maxTurns && turn.State.Alive)
            EmitDeath(turn);

        Commit(turn);
    }

    private void ResolveHeroAction(TurnDraft turn, HeroAction action)
    {
        switch (action)
        {
            case HeroAction.Potion:
                // Defensive: a potion with none left falls back to a normal attack so the turn still resolves.
                if (turn.State.Potions <= 0)
                {
                    ResolveAttack(turn, crit: false);
                    return;
                }

                turn.Add(new HeroActedPayload(HeroAction.Potion, 0.0, 0, false, false, false));
                return;

            case HeroAction.Crit:
                ResolveAttack(turn, crit: true);
                return;

            case HeroAction.Attack:
            default:
                ResolveAttack(turn, crit: false);
                return;
        }
    }

    private void ResolveAttack(TurnDraft turn, bool crit)
    {
        // RNG ORDER (fixed): the attack roll is always drawn; the crit gamble only for a crit action; the
        // crit's multiplier only when that gamble succeeds. A plain attack and a failed crit draw no more.
        var roll = _rng.NextDouble(GameRules.AttackRollMin, GameRules.AttackRollMax);
        var attackBase = GameRules.HeroAttackBase(turn.State.Level);

        var critSuccess = false;
        var multiplier = 1.0;
        if (crit)
        {
            critSuccess = _rng.Chance(GameRules.CritChance(turn.State.Level));
            multiplier = critSuccess
                ? _rng.NextDouble(GameRules.CritMultiplierMin, GameRules.CritMultiplierMax)
                : GameRules.GlanceMultiplier;
        }

        var damage = GameRules.RoundToInt(attackBase * roll * multiplier);
        var action = crit ? HeroAction.Crit : HeroAction.Attack;
        turn.Add(new HeroActedPayload(action, roll, damage, critSuccess, false, false));
    }

    private void ResolveKill(TurnDraft turn)
    {
        // Score, then level-ups, then the spawn: the score reads the killed slime's level and difficulty before the
        // spawn folds in, and the spawn reads the level the level-ups reach.
        // Score with the no-damage streak multiplier. newStreak is resolved here and logged, so the fold
        // sets it directly (no recomputation, no drift).
        var state = turn.State;
        var newStreak = state.TookDamageThisSlime ? 0 : state.Streak + 1;
        var delta = GameRules.KillScore(state.SlimeLevel, newStreak, state.SlimeDifficulty);
        var total = state.Score + delta;
        turn.Add(new ScoreChangedPayload(delta, total, newStreak));

        // The kill's XP was already folded into TotalXp by the hero.acted apply; emit a level-up event for
        // each threshold it crossed (usually zero or one).
        while (state.TotalXp >= GameRules.TotalXpToReach(state.Level + 1))
        {
            var newLevel = state.Level + 1;
            turn.Add(new HeroLeveledPayload(newLevel, GameRules.HeroMaxHp(newLevel)));
        }

        SpawnNextSlime(turn);
    }

    private void ResolveSlimeAttack(TurnDraft turn)
    {
        var state = turn.State;
        var slimeLevel = state.SlimeLevel;

        // RNG ORDER (fixed): hit?  -> if hit, dodged?  -> if landed, mitigated?
        var hit = _rng.Chance(GameRules.SlimeHitChance(slimeLevel));
        if (!hit)
        {
            turn.Add(new SlimeActedPayload(false, 0, false, false));
            return;
        }

        var dodged = _rng.Chance(GameRules.EffectiveDodge(state.Level, state.TurnsSinceLevelUp));
        if (dodged)
        {
            turn.Add(new SlimeActedPayload(true, 0, true, false));
            return;
        }

        var mitigated = _rng.Chance(GameRules.MitigationChance(state.TurnsSinceLevelUp));
        var baseDamage = GameRules.SlimeDamage(slimeLevel, state.SlimeDifficulty);
        var damage = mitigated ? GameRules.RoundToInt(baseDamage * GameRules.GlanceMultiplier) : baseDamage;
        turn.Add(new SlimeActedPayload(true, damage, false, mitigated));

        if (state.CurrentHp <= 0)
            EmitDeath(turn);
    }

    // The next slime takes the hero's level and one draw for its difficulty.
    private void SpawnNextSlime(TurnDraft turn)
    {
        var slimeLevel = turn.State.Level;
        var difficulty = GameRules.DrawDifficulty(_rng);
        turn.Add(new SlimeSpawnedPayload(slimeLevel, GameRules.SlimeMaxHp(slimeLevel, difficulty), difficulty));
    }

    private static void EmitDeath(TurnDraft turn)
    {
        var state = turn.State;
        if (!state.Alive)
            return;
        turn.Add(new HeroDiedPayload(state.Level, state.Score, state.SlimesDefeated));
    }

    // A draft on the live state, whose events carry the cause this engine holds now.
    private TurnDraft BeginTurn() => new(_live, _sessionId, _lastEventId);

    // Write the draft with one batch append, then fold the envelopes it returned into the live state, keep them as
    // LastTurnEvents, and hold the last one's id as the next batch's cause. None of this runs when the append throws.
    #region scenario-commit-turn
    private void Commit(TurnDraft turn)
    {
        var stored = _writer.Append(turn.Events);
        foreach (var envelope in stored)
            _live.Apply(envelope);

        _lastTurn.AddRange(stored);
        _lastEventId = stored[^1].Id;
    }
    #endregion
}
