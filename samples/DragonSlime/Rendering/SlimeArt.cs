using DragonSlime.Events;

namespace DragonSlime.Rendering;

/*
  SlimeArt: each difficulty's silhouette, colour and name, with the face's eyes and mouth drawn in. The art is not in
  the event log.

  In the rows below, E is the left eye, F the right eye and M the mouth. Easy has no mouth row; Hard's mouth is MM,
  the face's mouth glyph doubled.
*/
internal static class SlimeArt
{
    private static readonly string[] EasyRows = [".---.", "( E F )", "`---'"];
    private static readonly string[] NormalRows = [".____.", "( E  F )", "(  M   )", "`____'"];
    private static readonly string[] HardRows = ["\\^^^^^^/", ".________.", "(  E    F  )", "(    MM    )", "`________'"];

    // The most rows of any art.
    internal static int MaxRows { get; } = Math.Max(EasyRows.Length, Math.Max(NormalRows.Length, HardRows.Length));

    // The art's rows with the face drawn in, each padded on the left to sit centred in the art's widest row, and the
    // difficulty's colour.
    internal static (IReadOnlyList<string> Lines, AnsiColor Color) Render(SlimeDifficulty difficulty, SlimeFace face)
    {
        var rows = RowsOf(difficulty);
        var (leftEye, rightEye, mouth) = GlyphsOf(face);
        var width = rows.Max(row => row.Length);
        var lines = new List<string>(rows.Length);
        foreach (var row in rows)
        {
            var drawn = row.Replace('E', leftEye).Replace('F', rightEye).Replace('M', mouth);
            lines.Add(new string(' ', (width - row.Length) / 2) + drawn);
        }

        return (lines, ColorOf(difficulty));
    }

    internal static string NameOf(SlimeDifficulty difficulty) => difficulty switch
    {
        SlimeDifficulty.Easy => "Dribble",
        SlimeDifficulty.Normal => "Slime",
        SlimeDifficulty.Hard => "Brute",
        _ => throw new ArgumentOutOfRangeException(nameof(difficulty), difficulty, "not a slime difficulty"),
    };

    internal static AnsiColor ColorOf(SlimeDifficulty difficulty) => difficulty switch
    {
        SlimeDifficulty.Easy => AnsiColor.Green,
        SlimeDifficulty.Normal => AnsiColor.BrightBlue,
        SlimeDifficulty.Hard => AnsiColor.Red,
        _ => throw new ArgumentOutOfRangeException(nameof(difficulty), difficulty, "not a slime difficulty"),
    };

    private static string[] RowsOf(SlimeDifficulty difficulty) => difficulty switch
    {
        SlimeDifficulty.Easy => EasyRows,
        SlimeDifficulty.Normal => NormalRows,
        SlimeDifficulty.Hard => HardRows,
        _ => throw new ArgumentOutOfRangeException(nameof(difficulty), difficulty, "not a slime difficulty"),
    };

    // Each face's left eye, right eye and mouth.
    private static (char LeftEye, char RightEye, char Mouth) GlyphsOf(SlimeFace face) => face switch
    {
        SlimeFace.Normal => ('.', '.', '-'),
        SlimeFace.Hit => ('o', 'o', 'O'),
        SlimeFace.Crit => ('@', '@', '~'),
        SlimeFace.WeakHit => ('-', '-', '_'),
        SlimeFace.HitsYou => ('\\', '/', 'v'),
        SlimeFace.LowHp => (';', ';', '~'),
        SlimeFace.Dead => ('x', 'x', '_'),
        _ => throw new ArgumentOutOfRangeException(nameof(face), face, "not a slime face"),
    };
}
