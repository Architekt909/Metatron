using System.Globalization;
using DragonSlime.Engine;
using DragonSlime.Events;
using DragonSlime.Projection;
using Metatron;

namespace DragonSlime.Rendering;

/*
  KillScreen: the beat a kill turn shows before its own frame. The kill turn's batch already spawns the next slime, so
  the killed slime lives only in the state before the turn. BeatOf folds the turn's events into a copy of that state up
  to the first spawn: the HUD then shows the kill's score, XP and any level-up, and the arena shows the killed slime at
  0 HP. Render draws it through TurnView with the Dead face, so the beat has a turn frame's rows.
*/
internal static class KillScreen
{
    // The footer of a beat that waits for a key.
    internal const string WaitFooter = "Press any key.";

    // The kill turn's beat, or null when the turn has no events or no score.changed (no kill). before is the state at the
    // start of the turn; story is the turn's one narration, whose SlimeDefeated line the beat shows.
    internal static KillBeat? BeatOf(GameProjection before, IReadOnlyList<EventEnvelope> turnEvents, TurnStory story)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(turnEvents);
        ArgumentNullException.ThrowIfNull(story);

        var scored = turnEvents.Select(e => GamePayloads.Read(e)).OfType<ScoreChangedPayload>().FirstOrDefault();
        if (scored is null)
            return null;

        // Fold the turn up to, not including, its first spawn: hero.acted zeroes the slime's HP and awards the kill's
        // XP, score.changed and any hero.leveled follow, and the slime's level and difficulty stay the killed one's.
        var dead = before.Copy();
        foreach (var e in turnEvents)
        {
            if (GamePayloads.Read(e) is SlimeSpawnedPayload)
                break;
            dead.Apply(e);
        }

        return new KillBeat(
            dead,
            scored.Delta,
            GameRules.KillXp(before.SlimeLevel, before.SlimeDifficulty),
            story.DefeatFlavor ?? string.Empty);
    }

    // "<name> Lv L defeated: +S score, +X XP." for the killed slime.
    internal static string DefeatLine(KillBeat beat)
    {
        ArgumentNullException.ThrowIfNull(beat);
        var slime = beat.DeadState;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{SlimeArt.NameOf(slime.SlimeDifficulty)} Lv {slime.SlimeLevel} defeated: +{beat.ScoreGained} score, +{beat.XpGained} XP.");
    }

    // One TurnView frame of the beat: the dead state, the killed slime wearing the Dead face, the defeat line with its
    // flavour as the one log entry, and the footer.
    internal static void Render(TextWriter writer, KillBeat beat, string footer, RenderOptions options)
    {
        ArgumentNullException.ThrowIfNull(beat);
        TurnView.Render(
            writer,
            beat.DeadState,
            [new BattleLogLine(DefeatLine(beat), AnsiColor.BrightYellow, beat.DefeatFlavor)],
            SlimeFace.Dead,
            footer,
            options);
    }
}

// A kill turn's beat: the state with the turn folded up to its first spawn (the killed slime at 0 HP), the score and XP
// the kill gave, and the turn's SlimeDefeated line (empty when the turn drew none).
internal sealed record KillBeat(GameProjection DeadState, long ScoreGained, long XpGained, string DefeatFlavor);
