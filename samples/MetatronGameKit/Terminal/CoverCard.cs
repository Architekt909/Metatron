namespace MetatronGameKit.Terminal;

/*
  CoverCard — the "never flash-and-vanish" launch surface for a game sample. When a terminal game is
  launched from a GUI (double-clicked) with no arguments, the OS opens a console, the program prints its usage,
  and the window closes instantly — a cold-open player sees a flash of text and nothing else. This draws a
  full-screen how-to-play card and, on an interactive console, waits for a keypress, so the player can launch
  and understand the game with zero prior reading (PopCap approachability).

  The content (the lines) is game-specific; the pattern — clear, draw, wait-unless-piped — is shared, so every
  game built on the kit inherits "double-clicking the exe just works". The caller passes waitForKey =
  !Console.IsInputRedirected, so a piped / CI invocation never blocks on a key.
*/
internal static class CoverCard
{
    // Clear the screen, draw the card, and (if waitForKey) block until a keypress — returning it (default when
    // not waiting).
    internal static ConsoleKeyInfo Show(IReadOnlyList<string> lines, bool waitForKey)
    {
        ArgumentNullException.ThrowIfNull(lines);

        Console.Write(Ansi.ClearScreen);
        foreach (var line in lines)
            Console.WriteLine(line);

        return waitForKey ? Console.ReadKey(intercept: true) : default;
    }
}
