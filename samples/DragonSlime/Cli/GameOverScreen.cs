using System.Globalization;
using DragonSlime.Projection;

namespace DragonSlime.Cli;

// What the player chose at the recap.
internal enum RecapChoice
{
    NewGame,
    Quit,
}

// The recap after the fatal turn: its numbers, its keys and how it reads the choice.
internal static class GameOverScreen
{
    internal const string Prompt = "[N]ew game  [Q]uit";

    // The fallen hero's score, slimes felled and level from state, and turnsTaken.
    internal static string RecapLine(GameProjection state, int turnsTaken)
    {
        ArgumentNullException.ThrowIfNull(state);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"GAME OVER  score {state.Score}   slimes felled {state.SlimesDefeated}   level {state.Level}   turns {turnsTaken}");
    }

    // Reads keys until one chooses: N is a new game; Q, Escape or "no key" (end of input) quits; any other key is read
    // and ignored.
    internal static RecapChoice ReadChoice(IKeySource keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        while (true)
        {
            var key = keys.Next();
            if (key is null || key.Value.IsQuit)
                return RecapChoice.Quit;
            if (key.Value.Key is ConsoleKey.N || (key.Value.Key is null && char.ToLowerInvariant(key.Value.Char) == 'n'))
                return RecapChoice.NewGame;
        }
    }
}
