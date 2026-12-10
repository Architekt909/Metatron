using DragonSlime.Events;
using DragonSlime.Projection;

namespace DragonSlime.Engine;

/*
  AutoPlayer — a fixed, deterministic policy that turns "the current state" into "the next move," with zero
  human input. It is what makes a whole session reproducible from one seed: feed the same seed and the same
  state and you get the same decisions, every time, on every machine.

  Crucially it draws from its OWN policy RNG (seeded from the master seed plus a salt), NOT the engine's
  outcome RNG. Keeping the two streams separate means "what the auto-player decides" never perturbs "how a
  turn resolves" — both remain pure functions of the one logged seed, but they don't entangle.

  The policy is intentionally simple and legible: survive if you must, gamble sometimes, otherwise swing.
*/
internal sealed class AutoPlayer
{
    private readonly DeterministicRng _policy;

    internal AutoPlayer(DeterministicRng policyRng) => _policy = policyRng;

    internal HeroAction Decide(GameProjection state)
    {
        ArgumentNullException.ThrowIfNull(state);

        // 1. Survival first: heal when low on HP and a potion is in the bag.
        if (state.Potions > 0 && state.CurrentHp <= state.MaxHp * GameConstants.PotionHpThreshold)
            return HeroAction.Potion;

        // 2. Otherwise take the occasional crit gamble (one policy draw), else a dependable attack.
        return _policy.Chance(GameConstants.CritPolicyChance) ? HeroAction.Crit : HeroAction.Attack;
    }
}
