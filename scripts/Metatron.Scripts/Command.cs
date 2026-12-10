using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Metatron.Scripts;

/// <summary>What a finished program left behind when its output was captured.</summary>
/// <param name="ExitCode">The program's exit code.</param>
/// <param name="StandardOutput">Everything it wrote to standard output.</param>
/// <param name="StandardError">Everything it wrote to standard error.</param>
public sealed record CommandResult(int ExitCode, string StandardOutput, string StandardError)
{
    /// <summary>True when the program exited with 0.</summary>
    public bool Succeeded => ExitCode == ExitCodes.Success;
}

/// <summary>
/// A program to run: its name, its arguments, the folder to run it in, and changes to its environment. Immutable, so
/// a script can build one command and run variations of it. Arguments go to the program one by one
/// (<see cref="ProcessStartInfo.ArgumentList"/>), never through a shell, so no argument is ever split or re-quoted.
/// Environment changes apply to the child only; the script's own environment, and its caller's, never change.
/// </summary>
public sealed record Command
{
    private Command(string program, ImmutableArray<string> arguments)
    {
        Program = program;
        Arguments = arguments;
    }

    /// <summary>The program, found on PATH the way the operating system finds it.</summary>
    public string Program { get; }

    /// <summary>The arguments, in order.</summary>
    public ImmutableArray<string> Arguments { get; init; }

    /// <summary>The folder the program runs in; null means the script's current folder.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Variables to set (a value) or remove (null) in the child's environment.</summary>
    public ImmutableDictionary<string, string?> Environment { get; init; } = ImmutableDictionary<string, string?>.Empty;

    /// <summary>A command running <paramref name="program"/> with <paramref name="arguments"/>.</summary>
    public static Command Of(string program, params IEnumerable<string> arguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(program);
        ArgumentNullException.ThrowIfNull(arguments);
        return new Command(program, [.. arguments]);
    }

    /// <summary>The same command with more arguments on the end.</summary>
    public Command With(params IEnumerable<string> arguments) => this with { Arguments = Arguments.AddRange(arguments) };

    /// <summary>The same command, run in <paramref name="directory"/>.</summary>
    public Command In(string directory) => this with { WorkingDirectory = directory };

    /// <summary>The same command with <paramref name="name"/> set to <paramref name="value"/> in the child, or removed when null.</summary>
    public Command WithEnvironment(string name, string? value) => this with { Environment = Environment.SetItem(name, value) };

    /// <summary>
    /// Runs the program with the script's console: its output appears as it is written, with its own colours and
    /// progress. Returns its exit code.
    /// </summary>
    /// <exception cref="ScriptFailedException">The program is not installed or not on PATH (exit 127).</exception>
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        using var process = Start(redirect: false);
        await WaitOrKillAsync(process, cancellationToken).ConfigureAwait(false);
        return process.ExitCode;
    }

    /// <summary>Runs the program silently and returns what it wrote. Use it for a program whose output is data (git plumbing).</summary>
    /// <exception cref="ScriptFailedException">The program is not installed or not on PATH (exit 127).</exception>
    public async Task<CommandResult> CaptureAsync(CancellationToken cancellationToken = default)
    {
        using var process = Start(redirect: true);

        // Both streams are drained at once: reading one to the end first would deadlock a program that fills the
        // other's pipe buffer and blocks on it.
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        await WaitOrKillAsync(process, cancellationToken).ConfigureAwait(false);
        return new CommandResult(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }

    /// <summary>
    /// Runs the program, relays each line to the console as it arrives (standard output to standard output, standard
    /// error to standard error), and also keeps every line, in arrival order, for the script to inspect afterwards —
    /// a test transcript to count, a log to scan. When <paramref name="transcriptPath"/> is given, the lines are also
    /// written there as they arrive, so a run that is killed still leaves its transcript.
    /// </summary>
    /// <exception cref="ScriptFailedException">The program is not installed or not on PATH (exit 127).</exception>
    public async Task<CommandResult> TeeAsync(string? transcriptPath = null, CancellationToken cancellationToken = default)
    {
        var gate = new Lock();
        var combined = new StringBuilder();
        var errors = new StringBuilder();
        using var transcript = transcriptPath is null ? null : new StreamWriter(transcriptPath, append: false, Encoding.UTF8) { AutoFlush = true };

        void Relay(string? line, bool isError)
        {
            // A null line is the end of that stream, not a line.
            if (line is null)
            {
                return;
            }

            lock (gate)
            {
                (isError ? Console.Error : Console.Out).WriteLine(line);
                combined.AppendLine(line);
                if (isError)
                {
                    errors.AppendLine(line);
                }

                transcript?.WriteLine(line);
            }
        }

        using var process = Start(redirect: true, beforeStart: p =>
        {
            p.OutputDataReceived += (_, e) => Relay(e.Data, isError: false);
            p.ErrorDataReceived += (_, e) => Relay(e.Data, isError: true);
        });
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await WaitOrKillAsync(process, cancellationToken).ConfigureAwait(false);

        // The parameterless wait returns only once both redirected streams have delivered their last line, so the
        // text below is complete. The process has already exited, so it does not block.
        process.WaitForExit();
        lock (gate)
        {
            return new CommandResult(process.ExitCode, combined.ToString(), errors.ToString());
        }
    }

    /// <summary>The command as a person would type it, for messages. Arguments with spaces are quoted.</summary>
    public override string ToString() =>
        string.Join(' ', Arguments.Prepend(Program).Select(a => a.Contains(' ', StringComparison.Ordinal) ? $"\"{a}\"" : a));

    // Waits for the program to exit. When the wait is cancelled, the program and everything it started are killed
    // before the cancellation propagates, so a stopped script never leaves a build or a test host running behind it.
    private static async Task WaitOrKillAsync(Process process, CancellationToken cancellationToken)
    {
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // It exited between the cancellation and the kill: nothing is left to stop.
            }

            throw;
        }
    }

    private Process Start(bool redirect, Action<Process>? beforeStart = null)
    {
        var info = new ProcessStartInfo(Program)
        {
            UseShellExecute = false,
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect,
            WorkingDirectory = WorkingDirectory ?? string.Empty,
        };
        if (redirect)
        {
            info.StandardOutputEncoding = Encoding.UTF8;
            info.StandardErrorEncoding = Encoding.UTF8;
        }

        foreach (var argument in Arguments)
        {
            info.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in Environment)
        {
            if (value is null)
            {
                info.Environment.Remove(name);
            }
            else
            {
                info.Environment[name] = value;
            }
        }

        var process = new Process { StartInfo = info };
        beforeStart?.Invoke(process);
        try
        {
            process.Start();
            return process;
        }
        catch (Win32Exception exception)
        {
            process.Dispose();

            // Process.Start reports a program that is not on PATH as a Win32Exception on every operating system.
            throw new ScriptFailedException(
                $"could not start '{Program}': {exception.Message}. Install it, or put it on PATH, and run the script again.",
                ExitCodes.ToolMissing);
        }
    }
}
