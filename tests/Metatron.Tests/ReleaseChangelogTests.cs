using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace Metatron.Tests;

/// <summary>
/// The gate against a release shipping undocumented: the version this build reports must have its own
/// section in <c>CHANGELOG.md</c>.
///
/// <para><b>Why it matters.</b> Consumers pin a version and bump it deliberately. A release with no CHANGELOG
/// section leaves each of them to reconstruct what the release changed from the git log and the ADRs during
/// the bump, and a release with no ADR at all is then missed entirely.</para>
///
/// <para><b>Why a test and not a git hook.</b> This test runs inside both gates already (pre-commit's fast
/// tests and pre-push's full suite) with no new wiring; it is one implementation rather than a
/// <c>scripts/*.ps1</c> + <c>scripts/*.sh</c> pair, which would be a twin that can drift and needs a verifier to
/// hold it; and it cannot be waved through with <c>--no-verify</c>. The version bump is what the author always
/// does, so hanging the alarm on the bump, not on the commit, puts it where the mistake happens.</para>
///
/// <para><b>It is a gate, not a regression test:</b> it covers every version that does not exist yet. The day
/// someone raises <c>&lt;Version&gt;</c> without a matching section, the suite goes red and stays red until the
/// release is written up. That it passes whenever the CHANGELOG is current is the point.</para>
///
/// <para>The maintainer's publish script has its own copy of this check, because publish accepts an
/// explicit version argument that overrides the csproj and would therefore be invisible to this test.</para>
/// </summary>
public sealed class ReleaseChangelogTests
{
    // A CHANGELOG release heading: "## [0.42.0]" — the Keep a Changelog form this file has always used.
    // Tolerant of surrounding whitespace, anchored per line so prose mentioning a version never matches.
    private static readonly Regex ReleaseHeading = new(
        @"^[ \t]*##[ \t]+\[(?<version>[^\]]+)\]",
        RegexOptions.Multiline | RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    [Fact]
    public void The_shipping_version_has_its_own_CHANGELOG_section()
    {
        var changelog = ReadChangelog();
        var documented = DocumentedVersions(changelog);

        // VACUITY FLOOR. A gate that examines nothing renders identically to a gate that passed, and this one
        // is exactly one heading-format change away from examining nothing — rename "## [x]" to "## x" and the
        // regex quietly matches zero sections, after which EVERY release passes forever. Assert we actually
        // parsed a corpus before asking whether our version is in it. Cheap, and it is the only thing standing
        // between a real check and a permanently green no-op.
        documented.Should().NotBeEmpty(
            "CHANGELOG.md parsed to ZERO release sections, so this gate is examining nothing and would pass "
            + "for any version — the '## [x.y.z]' heading format has probably changed, and this test's regex "
            + "must be updated to match it");

        documented.Should().Contain(
            MetatronVersion.Current,
            "every shipped version needs its own CHANGELOG.md section — the packages carry version {0}, and a "
            + "consumer must be able to learn what changed for them without reading our git history "
            + "(newest documented: {1})",
            MetatronVersion.Current,
            documented[0]);
    }

    [Fact]
    public void The_built_assembly_reports_the_version_the_package_will_ship_under()
    {
        // The gate above reasons about MetatronVersion.Current; publishing reasons about <Version> in
        // src/Metatron/Metatron.csproj (the maintainer's publish script resolves it there and forces it onto
        // all four packages with -p:Version). Those are the same number by construction — but if they ever diverge,
        // the gate would be vetting a version nobody ships while the real one goes undocumented. Pin them
        // together so that failure is loud instead of silent.
        var csproj = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Metatron", "Metatron.csproj"));

        var declared = Regex.Match(
            csproj,
            @"<Version>(?<version>[^<]+)</Version>",
            RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(5));

        declared.Success.Should().BeTrue("src/Metatron/Metatron.csproj must declare a <Version> — it is what publish resolves and packs");

        MetatronVersion.Current.Should().Be(
            declared.Groups["version"].Value.Trim(),
            "the running assembly must report the same version the csproj declares, or the CHANGELOG gate "
            + "checks a different release than the one that ships");
    }

    /// <summary>Every version with a release heading, newest first (the order the file is written in).</summary>
    private static IReadOnlyList<string> DocumentedVersions(string changelog) =>
        [.. ReleaseHeading.Matches(changelog).Select(m => m.Groups["version"].Value.Trim())];

    private static string ReadChangelog()
    {
        var path = Path.Combine(RepoRoot(), "CHANGELOG.md");

        // Fail LOUD on a missing file rather than skipping. A skip here would be indistinguishable from a
        // pass in the gate's output, which is the precise failure mode this whole test exists to prevent.
        File.Exists(path).Should().BeTrue("CHANGELOG.md must exist at the repository root (looked in {0})", path);

        return File.ReadAllText(path);
    }

    /// <summary>
    /// The repository root, from this file's own compile-time path — the idiom the golden-fixture and
    /// legacy-database tests already use here, and the reason this test project deliberately sets
    /// <c>DeterministicSourcePaths=false</c> (see Metatron.Tests.csproj). Robust to the working directory,
    /// which differs between a bare <c>dotnet test</c> and the gate scripts.
    /// </summary>
    private static string RepoRoot([CallerFilePath] string callerFile = "")
    {
        // .../tests/Metatron.Tests/ReleaseChangelogTests.cs -> up three directories is the repo root.
        var testProjectDir = Path.GetDirectoryName(callerFile)!;
        return Path.GetFullPath(Path.Combine(testProjectDir, "..", ".."));
    }
}
