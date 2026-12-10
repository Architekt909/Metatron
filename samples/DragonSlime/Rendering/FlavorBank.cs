using DragonSlime.Engine;

namespace DragonSlime.Rendering;

/*
  FlavorBank — the knowingly-silly one-liners shown under the battle. This is the ONE thing that must never
  reach the event log (the granularity law): it is cosmetic, chosen at render time from a separate cosmetic
  RNG, with no immediate repeat per category. Because it never enters a payload, goldens stay stable and a
  replay re-picks lines freely while the numbers (which DO come from the log) stay identical. A test asserts
  no line here ever appears in any payload or golden.
*/
internal enum FlavorCategory
{
    HitLands,
    CritSuccess,
    CritWhiff,
    Potion,
    SlimeHits,
    Dodge,
    Mitigate,
    LevelUp,
    SlimeAppears,
    SlimeDefeated,
    GameOver,
}

internal sealed class FlavorBank
{
    private static readonly IReadOnlyDictionary<FlavorCategory, string[]> Pools =
        new Dictionary<FlavorCategory, string[]>
        {
            [FlavorCategory.HitLands] =
            [
                "the slime jiggles. you have jiggled the slime.",
                "the slime wobbles, visibly offended.",
                "\"stop hurting yourself!\" you tell the slime.",
                "a chunk of slime relocates.",
                "the slime quivers but holds a grudge.",
                "the slime is not pleased with any of this.",
                "the slime briefly reconsiders its life choices.",
            ],
            [FlavorCategory.CritSuccess] =
            [
                "CRITICAL! the slime briefly becomes a puddle.",
                "CRITICAL! you part the slime like wet cheese.",
                "CRITICAL! that one's going in the slime's diary.",
                "CRITICAL! the slime gains a sudden appreciation for physics.",
                "CRITICAL! the slime's ancestors felt that.",
                "CRITICAL! you fold the slime in half.",
            ],
            [FlavorCategory.CritWhiff] =
            [
                "big windup, little result. the slime mocks you. you feel mocked.",
                "you try your best but, honestly, it's not good enough.",
                "you commit fully to a tap.",
                "you telegraph the crit so hard the slime half-dodges out of pity.",
                "if this game had dice, that would have been a 1.",
                "you swing, the slime leans. you graze it. it is unimpressed.",
            ],
            [FlavorCategory.Potion] =
            [
                "you chug the potion. tastes like determination and pennies.",
                "thunder health (tm). get full. right now.",
                "you slam a health potion like it owes you money.",
                "minty, with notes of \"not dying.\"",
                "10 if (potion) 20 chug() 30 GOTO 10",
            ],
            [FlavorCategory.SlimeHits] =
            [
                "the slime body-slams you. dis-pleasant.",
                "the slime headbutts you. it has no head.",
                "the slime lunges at the speed of pudding.",
                "you take a faceful of motivated goo.",
                "the slime smacks you with a wet part of itself.",
                "the slime has moistened you.",
            ],
            [FlavorCategory.Dodge] =
            [
                "you sidestep. the slime whiffs majestically.",
                "nimble! the slime hits the floor it was already on.",
                "dodged! the slime is now mad AND tired.",
                "you weave. the goo sails past.",
                "you duck. the slime overcommits to nothing.",
            ],
            [FlavorCategory.Mitigate] =
            [
                "post-level-up swagger absorbs the hit.",
                "you brace. most of the goo bounces off.",
                "you face tank it....",
            ],
            [FlavorCategory.LevelUp] =
            [
                "LEVEL UP! you feel briefly invincible. enjoy it.",
                "DING. that's a level. enjoy it while it lasts.",
                "LEVEL UP! gun show. tickets. 2.",
                "LEVEL UP! reflexes sharpened, ego inflated.",
            ],
            [FlavorCategory.SlimeAppears] =
            [
                "a wild slime draws near.",
                "a slime oozes into frame, uninvited and moist.",
                "something gelatinous approaches.",
                "a slime arrives, dripping with ambition.",
                "wetness is the essence of moisture: a slime appears.",
                "something damp this way comes...",
            ],
            [FlavorCategory.SlimeDefeated] =
            [
                "the slimey scourge has stopped.",
                "victory! the slime is now a stain with stories.",
                "the slime collapses into a sad little splash.",
                "defeated. the slime files a complaint with the void.",
                "the slime files a hurt feelings report.",
            ],
            [FlavorCategory.GameOver] =
            [
                "GAME OVER. cause of death: aggressive pudding.",
                "you are slimed. the goo wins this round.",
                "you fall, defeated. the slime jiggles, victorious.",
                "GAME OVER. you went down swinging at nothing.",
                "moist and defeated, you fall to the ground.",
                "too moist to handle, you succumb to your wounds.",
            ],
        };

    // The complete set of lines, for the test that proves none ever leaks into a payload or golden.
    internal static IReadOnlyCollection<string> AllLines { get; } =
        [.. Pools.Values.SelectMany(lines => lines)];

    // The lines of one category, for tests that check which category a narration line's flavour came from.
    internal static IReadOnlyList<string> LinesOf(FlavorCategory category) => Pools[category];

    private readonly DeterministicRng _rng;
    private readonly Dictionary<FlavorCategory, int> _last = [];

    internal FlavorBank(DeterministicRng cosmeticRng) => _rng = cosmeticRng;

    internal string Pick(FlavorCategory category)
    {
        var pool = Pools[category];
        var index = _rng.NextInt(pool.Length);

        // No immediate repeat per category: if we'd show the same line twice running, nudge to the next.
        if (pool.Length > 1 && _last.TryGetValue(category, out var last) && index == last)
            index = (index + 1) % pool.Length;

        _last[category] = index;
        return pool[index];
    }

    // A "slime appears" line.
    internal string SlimeAppears() => Pick(FlavorCategory.SlimeAppears);
}
