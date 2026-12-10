using System.Diagnostics.CodeAnalysis;

namespace Metatron.Tool;

// A CLI-boundary failure that already carries its actionable message and the exit code to return. Thrown where a
// failure is classified (option parsing, opening, a refused export); caught once in Program.Run, which prints the
// message to stderr and returns the code. Keeps classification next to the cause instead of pattern-matching
// vendor exceptions far away. Never wraps: the message is the user-facing text.
[SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
    Justification = "Internal control-flow type carrying an exit code; the (code, message) shape is the only one used and it is never serialized or wrapped.")]
internal sealed class CliError(int exitCode, string message) : Exception(message)
{
    public int ExitCode { get; } = exitCode;

    // A mistake in the command line itself: exit 1, with the message as given.
    public static CliError Usage(string message) => new(Tool.ExitCode.UsageError, message);
}
