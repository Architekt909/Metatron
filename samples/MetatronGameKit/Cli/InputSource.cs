namespace MetatronGameKit.Cli;

/*
  InputSource — the game-agnostic input port. A turn-based terminal game needs input from one of two
  places:
    * an interactive keyboard (a real player), or
    * a redirected stdin stream (a scripted bot, a test, or CI play).

  This mirrors DragonSlime's PlayCommand.ReadAction (samples/DragonSlime/Cli/PlayCommand.cs), lifted here
  because a game needs scriptable input for its selfcheck / crash-resume harnesses — that a redirected
  stdin makes the whole game driveable by a test is itself a load-bearing lesson (it is how these samples
  are proven). See ADR-0080.

  The port delivers discrete input tokens and leaves the meaning to the game:
    * InputKey carries both the character (KeyChar) and the ConsoleKey, so a game can bind letters via Char
      and arrow keys via Key without the kit having to know any game's key map.
    * Next() returns null only at end-of-input, which happens for a scripted stream when it runs dry.
      Interactive input never ends (Console.ReadKey blocks); a game treats a quit key (Q/Escape) as quit
      itself — quitting is a game decision, not the port's.
*/
internal readonly record struct InputKey(char Char, ConsoleKey Key);

internal interface IInputSource
{
    // The next input token, or null at end-of-input (scripted streams only).
    InputKey? Next();
}

// Interactive keyboard: one intercepted keypress at a time (intercept:true so the key is not echoed to the
// screen — the game owns what is drawn). Never returns null; a real keyboard has no EOF.
internal sealed class InteractiveInputSource : IInputSource
{
    public InputKey? Next()
    {
        var key = Console.ReadKey(intercept: true);
        return new InputKey(key.KeyChar, key.Key);
    }
}

// Scripted stdin: one character at a time from a TextReader (Console.In when stdin is redirected). Returns
// null at EOF. ConsoleKey is None because a raw stream carries no key metadata — scripted play uses the
// character bindings (letters/digits), which is why the bot and tests drive with those.
internal sealed class ScriptedInputSource(TextReader reader) : IInputSource
{
    public InputKey? Next()
    {
        var ch = reader.Read();
        return ch < 0 ? null : new InputKey((char)ch, ConsoleKey.None);
    }
}

internal static class InputSource
{
    // Pick the right source for this process: scripted when stdin is redirected (bot/test/CI), interactive
    // otherwise. The single decision point so every game reads input the same way.
    internal static IInputSource ForConsole() =>
        Console.IsInputRedirected ? new ScriptedInputSource(Console.In) : new InteractiveInputSource();
}
