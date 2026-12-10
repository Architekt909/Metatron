using System.Reflection;

namespace Metatron;

/// <summary>
/// Reports the version of the running Metatron core library at runtime, so a consumer can stamp it into its
/// OWN provenance record — e.g. a "which kernel version wrote this run" marker in a <c>run.started</c>-style
/// event — and keep version-forensics from depending on out-of-band build metadata. Metatron deliberately does
/// NOT write this into the event log or the tamper-evident chain itself (a per-event version stamp would be
/// permanent envelope bloat, and the writer version rarely changes within a run — Metatron ADR-0084); exposing
/// the value here lets the consumer record it where it belongs, at whatever granularity it needs.
/// </summary>
public static class MetatronVersion
{
    /// <summary>
    /// The Metatron core library version as a clean semantic-version string (e.g. <c>"0.41.0"</c>), identical
    /// to the published NuGet package version. Any build-metadata suffix (<c>+&lt;metadata&gt;</c>) a build adds to
    /// the informational version is trimmed, so the value is stable across rebuilds of the same release and safe to
    /// compare against a known fix version. Never null or empty.
    /// </summary>
    public static string Current { get; } = Resolve(typeof(MetatronVersion).Assembly);

    // Resolves the version of `assembly`. A parameter rather than a fixed read of this assembly only so a test can hand it
    // an assembly that lacks the informational version and reach the fallback below.
    internal static string Resolve(Assembly assembly)
    {
        // The SDK stamps AssemblyInformationalVersionAttribute from this project's <Version> (the package
        // version). Reading an assembly-level attribute is trim/AOT-safe — assembly metadata is always
        // preserved and the attribute type is statically referenced here, so no reflection over open members.
        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        if (!string.IsNullOrEmpty(informational))
        {
            // Strip SemVer build metadata: the release identity a consumer compares against is the part before '+'.
            // A pathological leading '+' (a hand-set InformationalVersion) would strip to empty, so fall through
            // to the numeric fallback rather than return "".
            var plus = informational.IndexOf('+', StringComparison.Ordinal);
            var release = plus < 0 ? informational : informational[..plus];
            if (!string.IsNullOrEmpty(release))
                return release;
        }

        // Fallback for a host built without the informational-version attribute (or a degenerate one): the numeric
        // assembly version (Major.Minor.Build), which the SDK derives from <Version> too — note a prerelease
        // suffix, if any, is not represented here. Never expose a 4th/revision component.
        var assemblyVersion = assembly.GetName().Version;
        return assemblyVersion is null
            ? "0.0.0"
            : $"{assemblyVersion.Major}.{assemblyVersion.Minor}.{assemblyVersion.Build}";
    }
}
