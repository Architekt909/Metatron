using FluentAssertions;

namespace Metatron.Tests;

/// <summary>
/// Behavioural tests for <see cref="MetatronVersion"/> (Metatron ADR-0084): the value a consumer stamps into
/// its own provenance record. Assertions are shape-based, not a hardcoded release number, so they survive
/// every AUTO-PUBLISH version bump: they prove the reported value is a clean release id and how it is resolved.
/// That it equals the version THIS build ships under is pinned by <see cref="ReleaseChangelogTests"/>.
/// </summary>
public sealed class MetatronVersionTests
{
    [Fact]
    public void Current_is_a_clean_non_empty_semantic_version()
    {
        MetatronVersion.Current.Should().NotBeNullOrWhiteSpace();
        MetatronVersion.Current.Should().NotContain(
            "+",
            "any +<metadata> build-metadata suffix must be trimmed so the value is stable across rebuilds of one release");
        MetatronVersion.Current.Should().MatchRegex(
            @"^\d+\.\d+\.\d+",
            "the reported version must begin with a Major.Minor.Patch semver core");
    }

    [Fact]
    public void Current_is_computed_once_and_cached()
    {
        // Resolved in a static initializer and cached: repeated reads return the same instance, so a consumer
        // can call it on a hot provenance path without re-running reflection each time.
        MetatronVersion.Current.Should().BeSameAs(MetatronVersion.Current);
    }

    // The resolution rules, applied to assemblies built in memory so each branch is reachable: the running library
    // always carries an informational version, so its own read never reaches the fallbacks.
    [Theory]
    [InlineData("2.5.0+0123abc", "2.5.0")] // build metadata is trimmed
    [InlineData("2.5.0-beta.1", "2.5.0-beta.1")] // a prerelease suffix is kept
    [InlineData("+0123abc", "1.2.3")] // nothing before '+': falls back to the assembly version
    [InlineData(null, "1.2.3")] // no informational version at all: falls back to Major.Minor.Build
    public void Resolve_trims_build_metadata_and_falls_back_to_the_assembly_version(string? informational, string expected)
    {
        var name = new System.Reflection.AssemblyName("MetatronVersionProbe") { Version = new Version(1, 2, 3, 4) };
        System.Reflection.Emit.CustomAttributeBuilder[] attributes = informational is null
            ? []
            : [new(typeof(System.Reflection.AssemblyInformationalVersionAttribute).GetConstructor([typeof(string)])!, [informational])];
        var assembly = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(
            name, System.Reflection.Emit.AssemblyBuilderAccess.Run, attributes);

        MetatronVersion.Resolve(assembly).Should().Be(expected);
    }
}
