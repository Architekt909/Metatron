using System.Runtime.CompilerServices;

namespace Metatron.Testing;

/// <summary>
/// Committed golden fixtures for the replay oracle (Metatron ADR-0002/ADR-0019): files under
/// <c>Golden/_Fixtures/</c> beside the calling test source file (anchored via
/// <see cref="CallerFilePathAttribute"/>). Re-baselining is gated behind the
/// <c>METATRON_REBASELINE=1</c> environment variable so a golden can only change deliberately —
/// never because a test happened to run.
/// </summary>
/// <remarks>
/// Source-path anchoring requires the test project to set <c>DeterministicSourcePaths=false</c>:
/// CI builds with <c>ContinuousIntegrationBuild=true</c> remap source paths to <c>/_/…</c>, which
/// would make every committed golden read as "missing" in CI only. Test assemblies are never
/// shipped, so opting out there is safe.
/// </remarks>
public static class GoldenFile
{
    // The divergence report shows this many characters of agreeing text before the first difference, and a slice
    // this wide in all, so the reader sees where the two texts part and what follows.
    private const int DiffContextBefore = 40;
    private const int DiffSliceWidth = 80;

    /// <summary>True when <c>METATRON_REBASELINE=1</c> — the only sanctioned way to rewrite goldens.</summary>
    public static bool ShouldRebaseline =>
        string.Equals(Environment.GetEnvironmentVariable("METATRON_REBASELINE"), "1", StringComparison.Ordinal);

    /// <summary>Reads the committed golden named <paramref name="name"/> for the calling test file.</summary>
    /// <exception cref="FileNotFoundException">No golden of that name exists beside the calling test file. The
    /// message names the path it looked for and how to create the golden.</exception>
    public static string Read(string name, [CallerFilePath] string callerFile = "")
    {
        var path = FixturePath(name, callerFile);
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new FileNotFoundException(
                $"Golden '{name}' was not found at '{path}'. Run the test once with METATRON_REBASELINE=1 to create " +
                "it, then review and commit it. If the golden is committed and still not found, the build remapped " +
                "source paths (ContinuousIntegrationBuild=true): set DeterministicSourcePaths=false in the test " +
                "project; see the remarks on GoldenFile.",
                path,
                ex);
        }
    }

    /// <summary>Writes (re-baselines) the golden named <paramref name="name"/> for the calling test file.</summary>
    public static void Write(string name, string content, [CallerFilePath] string callerFile = "")
    {
        var path = FixturePath(name, callerFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>
    /// The golden-text workflow in one call: under <see cref="ShouldRebaseline"/> writes
    /// <paramref name="actual"/> as the new golden; otherwise reads the committed golden and throws (with
    /// a first-divergence diff) if <paramref name="actual"/> differs. Use it for state snapshots — the
    /// consumer serializes its projection state to a stable string and commits it next to the trace.
    /// </summary>
    public static void VerifyText(string name, string actual, [CallerFilePath] string callerFile = "")
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ShouldRebaseline)
        {
            Write(name, actual, callerFile);
            return;
        }

        var expected = Read(name, callerFile);
        if (string.Equals(expected, actual, StringComparison.Ordinal))
            return;

        // Point a human at the exact first divergent character, with surrounding context.
        var index = 0;
        var max = Math.Min(expected.Length, actual.Length);
        while (index < max && expected[index] == actual[index])
            index++;
        var from = Math.Max(0, index - DiffContextBefore);
        throw new InvalidOperationException(
            $"Golden '{name}' diverges at character {index}.\n" +
            $"expected …{Slice(expected, from)}\n" +
            $"actual   …{Slice(actual, from)}\n" +
            "Re-baseline only deliberately, by running the test with METATRON_REBASELINE=1, then review the new golden.");

        static string Slice(string text, int from) =>
            text[from..Math.Min(text.Length, from + DiffSliceWidth)].ReplaceLineEndings("\\n");
    }

    private static string FixturePath(string name, string callerFile)
    {
        var dir = Path.GetDirectoryName(callerFile)
            ?? throw new InvalidOperationException("No caller source path. See the DeterministicSourcePaths remark on GoldenFile.");
        return Path.Combine(dir, "Golden", "_Fixtures", name);
    }
}
