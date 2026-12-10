namespace Metatron.Scripts;

/// <summary>The bound on every regular expression the scripts run over a transcript or a source file.</summary>
internal static class TextScan
{
    /// <summary>
    /// How long one match may take. The patterns are linear, so a real transcript of many megabytes finishes far inside
    /// it; the bound only turns a pathological input into a reported failure instead of a hang.
    /// </summary>
    public const int TimeoutMilliseconds = 5_000;
}
