namespace MetatronGameKit.Cli;

// Thrown when the command line is malformed (missing/invalid args). The game's top-level boundary turns it
// into a clean message + usage text + exit code 1 — never a stack trace. Distinguishes "you typed it wrong"
// (exit 1) from "something failed at runtime" (exit 2). Carries the full set of standard exception
// constructors (analyzer-required, and good manners for an exception type).
//
// Lifted from DragonSlime's UsageException (samples/DragonSlime/Cli/UsageException.cs) — see ADR-0080.
internal sealed class UsageException : Exception
{
    public UsageException()
    {
    }

    public UsageException(string message)
        : base(message)
    {
    }

    public UsageException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
