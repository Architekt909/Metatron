using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Metatron.Scripts;

/// <summary>
/// The proof the <c>verify-trim</c> and <c>verify-aot</c> jobs share: publish the <c>tests/Metatron.TrimConsumer</c>
/// harness in a shipping shape (trimmed single-file, or NativeAOT), fail on any trim or AOT analyzer warning, then run
/// the published binary and pass its exit code on unchanged. The harness appends to an encrypted store, replays,
/// folds and verifies the hash chain, so a missing type or native library shows up as a failed run.
/// </summary>
public static partial class TrimConsumerProof
{
    private const string ProjectName = "Metatron.TrimConsumer";

    /// <summary>
    /// Every line of <paramref name="transcript"/> that reports a trim (IL2xxx) or AOT (IL3xxx) analyzer diagnostic.
    /// Such a diagnostic means the library, or the consumer pattern it documents, is not trim/AOT safe, which is
    /// exactly what the proof exists to catch; so any one of them fails it, whatever its severity.
    /// </summary>
    public static IReadOnlyList<string> FindAnalyzerWarnings(string transcript)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        return [.. transcript.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => AnalyzerCode().IsMatch(line))];
    }

    /// <summary>
    /// The runtime identifier to publish for when none is given: the one this machine's .NET runtime reports, such
    /// as <c>win-x64</c>, <c>linux-x64</c> or <c>osx-arm64</c>.
    /// </summary>
    public static string DefaultRuntimeIdentifier => RuntimeInformation.RuntimeIdentifier;

    /// <summary>
    /// Publishes the harness into <c>artifacts/<paramref name="outputFolder"/></c> with <paramref name="publishProperties"/>,
    /// checks the transcript, runs the binary and returns its exit code.
    /// </summary>
    /// <param name="shape">How the binary is described in messages, such as "trimmed single-file".</param>
    /// <param name="outputFolder">The folder under <c>artifacts/</c>; it is emptied first.</param>
    /// <param name="runtimeIdentifier">The runtime to publish for.</param>
    /// <param name="publishProperties">The MSBuild properties that choose the shape, each as <c>-p:Name=Value</c>.</param>
    /// <param name="publish">Adjusts the publish command, for example to extend its PATH; the identity when null.</param>
    /// <param name="publishFailureHint">A sentence appended to the message when the publish itself fails.</param>
    /// <exception cref="ScriptFailedException">The publish failed (its exit code), or it emitted an analyzer warning, or it produced no binary (exit 1).</exception>
    public static async Task<int> RunAsync(
        string shape,
        string outputFolder,
        string runtimeIdentifier,
        ImmutableArray<string> publishProperties,
        Func<Command, Command>? publish = null,
        string? publishFailureHint = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeIdentifier);
        var output = Repo.PathTo("artifacts", outputFolder);
        if (Directory.Exists(output))
        {
            Directory.Delete(output, recursive: true);
        }

        Job.Say($"publishing {ProjectName} as a {shape} binary (runtime {runtimeIdentifier}) into {output}");
        var command = Command.Of("dotnet", "publish", Repo.PathTo("tests", ProjectName, ProjectName + ".csproj"), "-c", "Release", "-r", runtimeIdentifier)
            .With(publishProperties)
            .With("-o", output, "--nologo");

        // Tee, not capture: an AOT publish takes minutes, and its progress must show as it happens.
        var published = await (publish ?? (c => c)).Invoke(command).TeeAsync().ConfigureAwait(false);
        if (!published.Succeeded)
        {
            throw new ScriptFailedException(
                $"the {shape} publish failed (exit {published.ExitCode}); see its output above.{(publishFailureHint is null ? string.Empty : " " + publishFailureHint)}",
                published.ExitCode);
        }

        var warnings = FindAnalyzerWarnings(published.StandardOutput);
        if (warnings.Count > 0)
        {
            throw new ScriptFailedException(
                $"the {shape} publish emitted {warnings.Count} trim/AOT analyzer diagnostic(s), and a clean publish is the point of this proof:"
                + Environment.NewLine + string.Join(Environment.NewLine, warnings.Select(w => "  " + w.Trim())));
        }

        var binary = new[] { ProjectName + ".exe", ProjectName }.Select(name => Path.Combine(output, name)).FirstOrDefault(File.Exists)
            ?? throw new ScriptFailedException($"the publish succeeded but left no {ProjectName} binary in {output}.");

        Job.Say($"running {binary}");
        var exitCode = await Command.Of(binary).RunAsync().ConfigureAwait(false);
        if (exitCode != ExitCodes.Success)
        {
            Job.Warn($"FAIL: the {shape} binary exited with {exitCode}.");
        }

        return exitCode;
    }

    // IL2xxx is the trim analyzer's range and IL3xxx the AOT analyzer's. Word boundaries keep a longer number, or a
    // name that merely contains the letters, from counting; case is ignored so no spelling of a code slips through.
    // The pattern cannot backtrack, so the timeout the analyzers require of every expression never fires.
    [GeneratedRegex(@"\bIL[23]\d{3}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex AnalyzerCode();
}
