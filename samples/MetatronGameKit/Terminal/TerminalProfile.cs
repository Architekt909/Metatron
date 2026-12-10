namespace MetatronGameKit.Terminal;

/*
  TerminalProfile — the one place the "should we use color / clear the screen / stay quiet?" question is
  answered. DragonSlime makes this decision in two places (DragonSlimeCli and PlayCommand); the kit keeps
  it in one type, so every verb of a game (and the game's goldens) makes the identical call.

  The decision is split into two methods on purpose:
    * Resolve(...) is pure — every input is an explicit argument, so the whole matrix (flags × redirect ×
      NO_COLOR) is trivially unit-testable with no environment fiddling.
    * Detect(...) reads the process's ambient signals (Console.IsOutputRedirected + the NO_COLOR env
      convention) and delegates to Resolve. The game calls Detect once at startup.

  Rules encoded here:
    * --quiet wins: quiet mode also disables color and the screen-clear (goldens/CI want plain, stable text).
    * Color is on only when wanted and useful: not --no-color, not piped/redirected, and NO_COLOR unset
      (https://no-color.org). Redirected stdout ⇒ never emit escape codes (they'd corrupt a captured trace).
    * ClearScreen is only meaningful on an interactive, non-quiet terminal.
    * --force-color overrides the ambient suppressors only — a redirected stdout and NO_COLOR. It does not
      override the explicit ones (--no-color, --quiet), because those are a direct instruction from the
      caller and silently ignoring one is worse than refusing the combination. The callers reject the
      contradictory pairs as a usage error, so this method never has to invent a precedence nobody asked for.
      The split exists because "redirected" is a guess about what the consumer wants (usually right: escape
      codes corrupt a captured trace) whereas --no-color is a fact about what the caller wants. A guess is
      overridable; a fact is not. Forcing color deliberately leaves ClearScreen alone: a caller who wants
      color in a pipe still does not want cursor-positioning escapes rewriting the captured stream.
*/
internal readonly record struct TerminalProfile(bool UseColor, bool Quiet, bool ClearScreen)
{
    // Pure decision — every input explicit. Test the full matrix through this.
    // forceColorFlag is last and defaults to false, so a caller with no --force-color flag leaves it out.
    internal static TerminalProfile Resolve(
        bool noColorFlag,
        bool quietFlag,
        bool outputRedirected,
        bool noColorEnv,
        bool forceColorFlag = false)
    {
        // The two ambient signals that merely infer color is unwanted; --force-color overrides exactly these.
        var ambientAllowsColor = !outputRedirected && !noColorEnv;
        var useColor = !quietFlag && !noColorFlag && (forceColorFlag || ambientAllowsColor);
        var clearScreen = !quietFlag && !outputRedirected;
        return new TerminalProfile(useColor, quietFlag, clearScreen);
    }

    // Ambient wiring: read the real stdout-redirect state and the NO_COLOR env, then delegate to Resolve.
    internal static TerminalProfile Detect(bool noColorFlag, bool quietFlag, bool forceColorFlag = false) =>
        Resolve(
            noColorFlag,
            quietFlag,
            Console.IsOutputRedirected,
            Environment.GetEnvironmentVariable("NO_COLOR") is not null,
            forceColorFlag);
}
