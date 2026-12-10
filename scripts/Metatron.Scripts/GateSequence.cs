using System.Globalization;

namespace Metatron.Scripts;

/// <summary>One step of a gate: its name, what to do when it fails, and the work, which returns an exit code.</summary>
/// <param name="Name">What the step does, as the progress line names it.</param>
/// <param name="Hint">What to do about a failure, printed under it.</param>
/// <param name="RunAsync">The work. 0 is a pass; anything else is the step's failure and becomes the gate's exit code.</param>
public sealed record GateStep(string Name, string Hint, Func<Task<int>> RunAsync);

/// <summary>
/// Runs gate steps in order and stops at the first that fails, naming it and exiting with its code. The commit hook and
/// <c>check</c> are both sequences of these, and their first two steps are the same two here.
/// </summary>
public static class GateSequence
{
    /// <summary>Verify the formatting without changing anything.</summary>
    public static GateStep FormatVerify { get; } = new(
        "format verify",
        "Run scripts/format.sh (or format.ps1) to apply the formatting, then run this again.",
        () => GateSteps.FormatAllAsync(verifyOnly: true));

    /// <summary>Build the solution.</summary>
    public static GateStep Build { get; } = new(
        "build",
        "Fix the errors above. In the strict projects, warnings are errors.",
        () => GateSteps.BuildSolution().RunAsync());

    /// <summary>
    /// Runs <paramref name="steps"/> in order, printing <c>[n/N] name</c> before each. Returns 0 when all pass, or the
    /// exit code of the first that fails, after naming it and its hint on standard error.
    /// </summary>
    public static async Task<int> RunAsync(IReadOnlyList<GateStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var position = string.Create(CultureInfo.InvariantCulture, $"{i + 1}/{steps.Count}");
            await Console.Out.WriteLineAsync().ConfigureAwait(false);
            Job.Say($"[{position}] {step.Name}");

            var exitCode = await step.RunAsync().ConfigureAwait(false);
            if (exitCode != ExitCodes.Success)
            {
                var skipped = i < steps.Count - 1 ? " The later steps did not run." : string.Empty;
                await Console.Error.WriteLineAsync().ConfigureAwait(false);
                Job.Warn(string.Create(CultureInfo.InvariantCulture, $"FAILED at step {position} ({step.Name}), exit code {exitCode}.{skipped}"));
                Job.Warn(step.Hint);
                return exitCode;
            }
        }

        return ExitCodes.Success;
    }
}
