using DragonSlime.Events;

namespace DragonSlime.Cli;

/*
  PlayerInput — the pure key-to-move mapping for interactive play, split out so it can be tested against
  hostile input directly (every byte, not just A/C/P). Unknown characters return null and are simply ignored
  by the loop — mashing the keyboard does nothing, it never crashes. Potion is only offered when one remains.
*/
internal static class PlayerInput
{
    internal static HeroAction? Playable(char c, int potions) => char.ToLowerInvariant(c) switch
    {
        'a' => HeroAction.Attack,
        'c' => HeroAction.Crit,
        'p' when potions > 0 => HeroAction.Potion,
        _ => null,
    };
}
