namespace DragonSlime.Cli;

/*
  Where play's keys come from. A source says itself whether a wait on it makes sense (CanWait): the console at a
  terminal can wait for a key the player chooses to press; a redirected stream cannot, because its next chars are the
  script's next moves. DragonSlime keeps its own key
  source rather than the game kit's (ADR-0080).
*/
internal interface IKeySource
{
    // True when a wait shows the player a screen and reads a key the player chose to press.
    bool CanWait { get; }

    // The next key; null is end of input ("no key").
    KeyPress? Next();

    // Forgets keys pressed before a wait's screen was drawn.
    void DropTypedAhead();
}

// One key: its char, and its console key (null for a stream, whose chars have no key).
internal readonly record struct KeyPress(char Char, ConsoleKey? Key)
{
    // Q or Escape at the console, 'q' or 'Q' on a stream: the key that quits.
    internal bool IsQuit => Key is ConsoleKey.Q or ConsoleKey.Escape || (Key is null && char.ToLowerInvariant(Char) == 'q');
}

// The console at a terminal: a wait reads the next key pressed.
internal sealed class ConsoleKeySource : IKeySource
{
    public bool CanWait => true;

    public KeyPress? Next()
    {
        var key = Console.ReadKey(intercept: true);
        return new KeyPress(key.KeyChar, key.Key);
    }

    public void DropTypedAhead()
    {
        while (Console.KeyAvailable)
            Console.ReadKey(intercept: true);
    }
}

// A text stream, one char per key; canWait is set by its constructor's caller. DropTypedAhead keeps typed-ahead chars,
// as they are the stream's next keys.
internal sealed class StreamKeySource(TextReader input, bool canWait) : IKeySource
{
    public bool CanWait => canWait;

    public KeyPress? Next()
    {
        var c = input.Read();
        return c < 0 ? null : new KeyPress((char)c, null);
    }

    public void DropTypedAhead()
    {
        // A script's next chars are its next keys; none is dropped.
    }
}

internal static class KeySources
{
    // Play's key source: the console at a terminal, or Console.In as a stream that cannot wait when stdin is redirected.
    internal static IKeySource ForConsole() =>
        Console.IsInputRedirected ? new StreamKeySource(Console.In, canWait: false) : new ConsoleKeySource();
}
