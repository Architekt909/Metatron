namespace Metatron.Scripts;

/// <summary>
/// Lets a script clean up after a Ctrl+C. By default Ctrl+C ends a .NET program at once, and its <c>finally</c>
/// blocks never run, so a temporary folder or a git worktree would be left behind. A script that owns such things
/// calls <see cref="SurviveFirstCtrlC"/> once at the start: the first Ctrl+C then does not end the script. The program
/// the script is waiting on shares its console, receives the same Ctrl+C and stops; the script's wait returns, its
/// cleanup runs, and <see cref="ThrowIfRequested"/> keeps it from starting another step. A second Ctrl+C ends the
/// script at once, so a stuck script can still be stopped.
/// </summary>
public static class Interruption
{
    /// <summary>The exit code of a script stopped by Ctrl+C: 128 plus the number of the interrupt signal, as a shell reports it.</summary>
    public const int ExitCode = ExitCodes.Interrupted;

    private static int _requested;
    private static int _installed;

    /// <summary>True once Ctrl+C has been pressed.</summary>
    public static bool Requested => Volatile.Read(ref _requested) != 0;

    /// <summary>Makes the first Ctrl+C a request to stop after cleanup instead of an immediate end. Safe to call twice.</summary>
    public static void SurviveFirstCtrlC()
    {
        if (Interlocked.Exchange(ref _installed, 1) == 0)
        {
            Console.CancelKeyPress += OnCancelKeyPress;
        }
    }

    /// <summary>Stops the script before its next step once Ctrl+C has been pressed.</summary>
    /// <exception cref="ScriptFailedException">Ctrl+C was pressed (exit <see cref="ExitCode"/>).</exception>
    public static void ThrowIfRequested()
    {
        if (Requested)
        {
            throw new ScriptFailedException("interrupted by Ctrl+C; stopped after cleaning up.", ExitCode);
        }
    }

    private static void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e) =>
        e.Cancel = Interlocked.Exchange(ref _requested, 1) == 0;
}
