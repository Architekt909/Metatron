using System.Globalization;
using System.Text;
using DragonSlime.Engine;
using DragonSlime.Projection;

namespace DragonSlime.Rendering;

/*
  TurnView — composes one full screen from the folded state plus the turn's narration. It writes to an
  injected TextWriter (Console.Out at runtime, a StringWriter in tests) and never reads input, so the same
  render path serves `play`, `replay`, and the test suite. Color and screen-clearing are options: turn both
  off and you get clean plain text for a pipe, CI, or a golden.
*/
internal sealed record RenderOptions(bool Color, bool ClearScreen)
{
    // Plain, append-only output — what tests and pipes want.
    internal static RenderOptions Plain { get; } = new(Color: false, ClearScreen: false);
}

internal static class TurnView
{
    // The slime's HP bar: SlimeBarCells cells between its brackets.
    private const int SlimeBarCells = 10;

    // The slime's HP value is right-aligned in at least this many columns, so its bar and art stay where they are.
    private const int SlimeValueWidth = 9;
    private const string SlimeHpLabel = " HP";

    // The slime block is its HP row, its art and its nameplate; the art is at most SlimeArt.MaxRows rows.
    private static readonly int SlimeBlockMaxRows = 1 + SlimeArt.MaxRows + 1;

    private const string HudIndent = "   ";

    // The battle log holds this many entries.
    internal const int BattleLogRows = 2;

    // An outcome plus its flavor longer than an 80-column terminal would wrap and push the rest of the frame down,
    // so the flavor moves to its own row instead.
    internal const int ScreenColumns = 80;
    private const string BattleLogIndent = "   > ";

    // The flavor row sits two spaces right of the outcome's indent, so it reads as a continuation of the outcome.
    private const string BattleLogContinuationIndent = "       ";

    // An entry takes its outcome row and at most one flavor row, so the log pads to this many rows per entry.
    private const int BattleLogRowsPerEntry = 2;

    // The hero's HP colour bands: green above half health, yellow above a quarter, red below.
    private const double HealthyHpRatio = 0.5;
    private const double WoundedHpRatio = 0.25;

    // The level-up dodge/mitigation surge is called out in the HUD only while it still has bite.
    private const int SurgeLabelTurns = 2;

    internal static void Render(
        TextWriter writer,
        GameProjection state,
        IReadOnlyList<BattleLogLine> battleLog,
        SlimeFace face,
        string footer,
        RenderOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(battleLog);

        var sb = new StringBuilder();
        if (options.ClearScreen)
            sb.Append(Ansi.ClearScreen);

        var name = Ansi.Sanitize(state.HeroName, GameConstants.MaxHeroNameLength);

        // Title + summary.
        sb.Append(Ansi.Paint("== Slime & Sequence ==", AnsiColor.BrightYellow, options.Color))
            .Append("  ")
            .AppendLine(Ansi.Paint("hero " + name, AnsiColor.White, options.Color));
        var streak = state.Streak > 0
            ? string.Create(CultureInfo.InvariantCulture, $"   streak x{GameRules.StreakMultiplier(state.Streak):0.#}")
            : string.Empty;
        sb.AppendLine(Ansi.Paint(
            string.Create(CultureInfo.InvariantCulture, $"seed {state.Seed}   score {state.Score}   slimes felled {state.SlimesDefeated}{streak}"),
            AnsiColor.Gray,
            options.Color));
        sb.AppendLine();

        // The arena: the slime, wearing the turn's face, with its HP row above its head and its nameplate below.
        AppendArena(sb, state, face, options.Color);
        sb.AppendLine();

        // The hero's row: HP, level and how much of it is left to earn, potions, and the dodge chance.
        sb.Append(HudIndent)
            .Append(Ansi.Paint("You: ", AnsiColor.BrightWhite, options.Color))
            .Append(Ansi.Paint(string.Create(CultureInfo.InvariantCulture, $"HP: {state.CurrentHp}/{state.MaxHp}"), HpColor(state), options.Color))
            .Append("   ").Append(Level(state, options.Color))
            .Append("   ").Append(Potions(state, options.Color)).Append("   ").AppendLine(Dodge(state, options.Color));
        sb.AppendLine();

        // Battle log: the outcome, then its flavor on the same row when both fit in ScreenColumns, otherwise the flavor
        // on its own row below. Rows are padded with blanks up to BattleLogRows x BattleLogRowsPerEntry, so the frame
        // keeps one height whichever entries wrap.
        var logRows = 0;
        foreach (var line in battleLog)
        {
            sb.Append(BattleLogIndent).Append(Ansi.Paint(line.Outcome, line.OutcomeColor, options.Color));
            var flavor = Ansi.Paint(line.Flavor, AnsiColor.Gray, options.Color);
            if (line.Flavor.Length == 0)
            {
                sb.AppendLine();
                logRows++;
            }
            else if (BattleLogIndent.Length + line.Outcome.Length + 1 + line.Flavor.Length <= ScreenColumns)
            {
                sb.Append(' ').AppendLine(flavor);
                logRows++;
            }
            else
            {
                sb.AppendLine().Append(BattleLogContinuationIndent).AppendLine(flavor);
                logRows += 2;
            }
        }

        for (; logRows < BattleLogRows * BattleLogRowsPerEntry; logRows++)
            sb.AppendLine();
        sb.AppendLine();

        sb.Append("   ").AppendLine(footer);

        writer.Write(sb.ToString());
        writer.Flush();
    }

    // The slime block, bottom-aligned so any blank rows go above it. The arena's height is SlimeBlockMaxRows, from
    // SlimeArt.MaxRows, not the slime on screen's, so the rows under it stay put.
    private static void AppendArena(StringBuilder sb, GameProjection state, SlimeFace face, bool color)
    {
        var slime = SlimeBlock(state, face, color);
        var rows = Math.Max(SlimeBlockMaxRows, slime.Rows.Count);
        var slimeTop = rows - slime.Rows.Count;

        for (var row = 0; row < rows; row++)
        {
            var slimeRow = row - slimeTop;
            var text = slimeRow >= 0 && slimeRow < slime.Rows.Count ? slime.Rows[slimeRow].Text : string.Empty;
            sb.AppendLine((HudIndent + text).TrimEnd());
        }
    }

    // Cells lit out of cells: one per full share of max (integer division, so a step is exact), at least one while
    // current is above 0, and all of them only at max.
    private static int FilledCells(long current, long max, int cells)
    {
        if (current <= 0 || max <= 0)
            return 0;
        if (current >= max)
            return cells;
        return Math.Max(1, (int)(current * cells / max));
    }

    // The slime's rows, each with its visible width: "<hp>/<max> [bar] HP" over its art, then "<name> Lv N" centred
    // under the art, all in the slime's colour. The art is centred under the bar. A slime at 0 HP draws only with the
    // Dead face; otherwise it has no rows, like no slime at all. Width is the block's column width, the same either way.
    private static (List<(string Text, int Width)> Rows, int Width) SlimeBlock(GameProjection state, SlimeFace face, bool color)
    {
        var barColumns = SlimeBarCells + 2;
        if (!state.HasSlime || (state.SlimeHp <= 0 && face != SlimeFace.Dead))
            return ([], SlimeValueWidth + 1 + barColumns + SlimeHpLabel.Length);

        var (art, slimeColor) = SlimeArt.Render(state.SlimeDifficulty, face);
        var value = string.Create(CultureInfo.InvariantCulture, $"{state.SlimeHp}/{state.SlimeMaxHp}");
        var valueWidth = Math.Max(SlimeValueWidth, value.Length);
        var barStart = valueWidth + 1;
        var width = barStart + barColumns + SlimeHpLabel.Length;
        var artWidth = art.Max(line => line.Length);
        var artStart = barStart + ((barColumns - artWidth) / 2);
        var name = string.Create(CultureInfo.InvariantCulture, $"{SlimeArt.NameOf(state.SlimeDifficulty)} Lv {state.SlimeLevel}");
        var nameStart = Math.Max(0, artStart + ((artWidth - name.Length) / 2));

        var rows = new List<(string Text, int Width)>(art.Count + 2)
        {
            (new string(' ', valueWidth - value.Length) + Ansi.Paint(value, slimeColor, color) + " "
                + Bar(state.SlimeHp, state.SlimeMaxHp, slimeColor, color) + Ansi.Paint(SlimeHpLabel, slimeColor, color), width),
        };
        foreach (var line in art)
            rows.Add((new string(' ', artStart) + Ansi.Paint(line, slimeColor, color), artStart + line.Length));
        rows.Add((new string(' ', nameStart) + Ansi.Paint(name, slimeColor, color), nameStart + name.Length));
        return (rows, Math.Max(width, rows.Max(row => row.Width)));
    }

    private static AnsiColor HpColor(GameProjection state)
    {
        var ratio = state.MaxHp <= 0 ? 0.0 : (double)state.CurrentHp / state.MaxHp;
        return ratio > HealthyHpRatio ? AnsiColor.Green : ratio > WoundedHpRatio ? AnsiColor.Yellow : AnsiColor.Red;
    }

    private static string Bar(int current, long max, AnsiColor color, bool enabled)
    {
        var filled = FilledCells(current, max, SlimeBarCells);
        var bar = "[" + new string('#', filled) + new string('-', SlimeBarCells - filled) + "]";
        return Ansi.Paint(bar, color, enabled);
    }

    // "Lv N (Z% away)": Z is the share of this level's XP still to earn, rounded up, so it reads 0% only once earned.
    private static string Level(GameProjection state, bool color)
    {
        var span = state.XpForThisLevel;
        var away = span <= 0 ? 0 : ((Math.Max(0, span - state.XpIntoLevel) * 100) + span - 1) / span;
        return Ansi.Paint(string.Create(CultureInfo.InvariantCulture, $"Lv {state.Level} ({away}% away)"), AnsiColor.BrightWhite, color);
    }

    private static string Potions(GameProjection state, bool color) =>
        Ansi.Paint(string.Create(CultureInfo.InvariantCulture, $"Potions {state.Potions}"), AnsiColor.BrightGreen, color);

    private static string Dodge(GameProjection state, bool color)
    {
        // The odds and the surge label are those of the slime's next attack.
        var turns = state.TurnsSinceLevelUpAtNextAttack;
        var pct = (int)Math.Round(GameRules.EffectiveDodge(state.Level, turns) * 100, MidpointRounding.AwayFromZero);
        var surge = turns <= SurgeLabelTurns ? " (surge!)" : string.Empty;
        return Ansi.Paint(string.Create(CultureInfo.InvariantCulture, $"Dodge chance {pct}%{surge}"), AnsiColor.BrightBlue, color);
    }
}
