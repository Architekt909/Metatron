using DragonSlime.Events;
using Metatron;
using static System.FormattableString;

namespace DragonSlime.Rendering;

/*
  TurnNarration — turns the resolved events of one turn into up to two battle-log lines: the hero's action,
  then the strongest consequence (a death keeps the blow's damage line). Each line states the outcome plainly
  ("You hit for 12."), then adds cosmetic flavor that is never logged. It reads the same events the projection folded, so the numbers come straight
  from the log. This is the bridge between "what the log says happened" and "what the player reads".
*/
internal static class TurnNarration
{
    // The turn's battle-log lines: Tell's lines.
    internal static IReadOnlyList<BattleLogLine> Build(IReadOnlyList<EventEnvelope> turnEvents, FlavorBank flavor) =>
        Tell(turnEvents, flavor).Lines;

    // The turn's battle-log lines, and the SlimeDefeated line the turn drew at its score.changed (null when it drew
    // none). A level-up or a death can take that line's place in Lines; DefeatFlavor keeps it.
    internal static TurnStory Tell(IReadOnlyList<EventEnvelope> turnEvents, FlavorBank flavor)
    {
        ArgumentNullException.ThrowIfNull(turnEvents);
        ArgumentNullException.ThrowIfNull(flavor);

        BattleLogLine? heroLine = null;
        BattleLogLine? consequence = null;
        string? defeatFlavor = null;
        var sawSpawn = false;

        foreach (var e in turnEvents)
        {
            switch (GamePayloads.Read(e))
            {
                case HeroActedPayload hero:
                    heroLine = hero.Action switch
                    {
                        HeroAction.Potion => new("Full heal.", AnsiColor.BrightGreen, flavor.Pick(FlavorCategory.Potion)),
                        HeroAction.Crit when hero.Crit =>
                            new(Invariant($"Crit hit for {hero.Damage}."), AnsiColor.BrightYellow, flavor.Pick(FlavorCategory.CritSuccess)),
                        HeroAction.Crit => new(Invariant($"Weak hit for {hero.Damage}."), AnsiColor.Yellow, flavor.Pick(FlavorCategory.CritWhiff)),
                        _ => new(Invariant($"You hit for {hero.Damage}."), AnsiColor.Yellow, flavor.Pick(FlavorCategory.HitLands)),
                    };
                    break;

                case SlimeActedPayload slime:
                    consequence = !slime.Hit ? new("The slime misses.", AnsiColor.BrightBlue, "its attack flops harmlessly.")
                        : slime.DodgedByHero ? new("You dodge.", AnsiColor.BrightBlue, flavor.Pick(FlavorCategory.Dodge))
                        : slime.Mitigated
                            ? new(Invariant($"You take {slime.Damage} damage, halved."), AnsiColor.Red, flavor.Pick(FlavorCategory.Mitigate))
                        : new(Invariant($"You take {slime.Damage} damage."), AnsiColor.Red, flavor.Pick(FlavorCategory.SlimeHits));
                    break;

                case ScoreChangedPayload:
                    // A kill happened. Only claim "defeated" if nothing stronger (a level-up or death) speaks.
                    if (consequence is null)
                    {
                        defeatFlavor = flavor.Pick(FlavorCategory.SlimeDefeated);
                        consequence = FlavorOnly(defeatFlavor);
                    }

                    break;

                case HeroLeveledPayload leveled:
                    consequence = new(Invariant($"You reach level {leveled.NewLevel}."), AnsiColor.Cyan, flavor.Pick(FlavorCategory.LevelUp));
                    break;

                case HeroDiedPayload:
                    // The killing blow keeps its damage line; the game-over flavor replaces that line's own flavor.
                    var gameOver = flavor.Pick(FlavorCategory.GameOver);
                    consequence = consequence is null ? FlavorOnly(gameOver) : consequence with { Flavor = gameOver };
                    break;

                case SlimeSpawnedPayload:
                    sawSpawn = true;
                    break;

                default:
                    break;
            }
        }

        var lines = new List<BattleLogLine>(TurnView.BattleLogRows);
        if (heroLine is not null)
            lines.Add(heroLine);
        if (consequence is not null)
            lines.Add(consequence);

        // A turn with a spawn and no hero or slime line is the opening frame: announce the first slime.
        if (lines.Count == 0 && sawSpawn)
            lines.Add(FlavorOnly(flavor.SlimeAppears()));

        return new TurnStory(lines, defeatFlavor);
    }

    // A line with no number to report (a slime appears or falls, the hero dies): the flavor is the whole story.
    private static BattleLogLine FlavorOnly(string text) => new(text, AnsiColor.Gray, string.Empty);
}

// One battle-log line: what happened, the color that marks it, and a flavor line (empty when there is none).
internal sealed record BattleLogLine(string Outcome, AnsiColor OutcomeColor, string Flavor);

// One turn's narration: its battle-log lines and the SlimeDefeated line it drew, if any.
internal sealed record TurnStory(IReadOnlyList<BattleLogLine> Lines, string? DefeatFlavor);
