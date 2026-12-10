namespace Metatron.Scripts;

/// <summary>
/// The exit codes every script shares. A script that runs another program passes that program's own exit code on
/// unchanged; these are the codes a script chooses itself.
/// </summary>
public static class ExitCodes
{
    /// <summary>Everything the script was asked to do succeeded.</summary>
    public const int Success = 0;

    /// <summary>A step failed. The message on standard error says which one.</summary>
    public const int Failure = 1;

    /// <summary>The arguments were wrong. Nothing ran; the usage text was printed.</summary>
    public const int Usage = 2;

    /// <summary>The script was stopped by Ctrl+C: 128 plus the interrupt signal's number, as a shell reports it.</summary>
    public const int Interrupted = 130;

    /// <summary>A program the script needs (dotnet, git, a vendor tool) is not installed or not on PATH.</summary>
    public const int ToolMissing = 127;
}
