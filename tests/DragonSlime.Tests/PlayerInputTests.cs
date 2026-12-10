using DragonSlime.Cli;
using DragonSlime.Events;

namespace DragonSlime.Tests;

/*
  The interactive key-to-move mapping, exercised against every character — not just A/C/P. The contract:
  only a/c/p (any case) are playable, potion only when one remains, and EVERYTHING else is ignored (returns
  null) rather than doing something surprising or throwing. That's the keyboard-mash guarantee for `play`.
*/
public sealed class PlayerInputTests
{
    [Theory]
    [InlineData('a')]
    [InlineData('A')]
    public void Attack_keys_map_to_attack(char key) =>
        PlayerInput.Playable(key, potions: 3).Should().Be(HeroAction.Attack);

    [Theory]
    [InlineData('c')]
    [InlineData('C')]
    public void Crit_keys_map_to_crit(char key) =>
        PlayerInput.Playable(key, potions: 3).Should().Be(HeroAction.Crit);

    [Fact]
    public void Potion_is_offered_when_one_remains() =>
        PlayerInput.Playable('p', potions: 1).Should().Be(HeroAction.Potion);

    [Fact]
    public void Potion_is_ignored_when_empty() =>
        PlayerInput.Playable('p', potions: 0).Should().BeNull();

    [Theory]
    [InlineData('q')]
    [InlineData('x')]
    [InlineData('1')]
    [InlineData(' ')]
    [InlineData('\0')]
    [InlineData('')]
    [InlineData('\n')]
    public void Unknown_keys_are_ignored(char key) =>
        PlayerInput.Playable(key, potions: 3).Should().BeNull();

    [Fact]
    public void Only_a_c_p_are_ever_playable_across_the_whole_char_range()
    {
        for (var i = 0; i <= 0xFFFF; i++)
        {
            var c = (char)i;
            var lower = char.ToLowerInvariant(c);
            var shouldBePlayable = lower is 'a' or 'c' or 'p';
            var action = PlayerInput.Playable(c, potions: 3);
            (action is not null).Should().Be(shouldBePlayable, $"for char U+{i:X4}");
        }
    }
}
