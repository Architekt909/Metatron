namespace Metatron.Scripts;

/// <summary>
/// The frame every script runs in. It prints the usage text on request, turns a <see cref="UsageException"/> or a
/// <see cref="ScriptFailedException"/> into its message and exit code, and reports anything else as a fault in the script
/// itself. Every message a script prints starts with the script's name, so output from nested steps stays readable.
/// </summary>
public static class Job
{
    // Set to show the stack of an unexpected exception; by default a user sees one plain line.
    private const string TraceVariable = "METATRON_SCRIPT_TRACE";

    private static string _name = "script";

    /// <summary>
    /// Runs <paramref name="body"/> as the script named <paramref name="name"/> and returns the exit code for the
    /// process. <paramref name="arguments"/> is checked for a help request first; pass an empty list for a script that
    /// hands every argument to another program, so that program answers the help request itself.
    /// </summary>
    public static async Task<int> RunAsync(string name, string usage, IReadOnlyList<string> arguments, Func<Task<int>> body)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(usage);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(body);
        _name = name;

        if (CommandLine.AsksForHelp(arguments))
        {
            await Console.Out.WriteLineAsync(usage.TrimEnd()).ConfigureAwait(false);
            return ExitCodes.Success;
        }

        try
        {
            return await body().ConfigureAwait(false);
        }
        catch (UsageException exception)
        {
            await Console.Error.WriteLineAsync($"{name}: {exception.Message}").ConfigureAwait(false);
            await Console.Error.WriteLineAsync(usage.TrimEnd()).ConfigureAwait(false);
            return ExitCodes.Usage;
        }
        catch (ScriptFailedException failure)
        {
            await Console.Error.WriteLineAsync($"{name}: {failure.Message}").ConfigureAwait(false);
            return failure.ExitCode;
        }
#pragma warning disable CA1031 // The last line of defence: any other exception is a fault in the script, reported once, plainly.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            var detail = string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable(TraceVariable))
                ? $"(set {TraceVariable}=1 to see where)"
                : exception.ToString();
            await Console.Error.WriteLineAsync($"{name}: the script itself failed: {exception.GetType().Name}: {exception.Message} {detail}")
                .ConfigureAwait(false);
            return ExitCodes.Failure;
        }
    }

    /// <summary>Prints a progress line on standard output, prefixed with the script's name.</summary>
    public static void Say(string message) => Console.Out.WriteLine($"{_name}: {message}");

    /// <summary>Prints a warning or failure line on standard error, prefixed with the script's name.</summary>
    public static void Warn(string message) => Console.Error.WriteLine($"{_name}: {message}");
}
