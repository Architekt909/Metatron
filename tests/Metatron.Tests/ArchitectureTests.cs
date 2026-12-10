using System.Reflection;
using System.Runtime.InteropServices;
using NetArchTest.Rules;

namespace Metatron.Tests;

/// <summary>
/// Architecture guardrails (Metatron ADR-0001 governance). These encode the foundation's boundaries as
/// executable tests so they hold from the first slice and keep holding as code is added: the pure
/// <c>Metatron</c> project must never depend on its SQLite adapter, on the SQLite vendor stack, or
/// on any consumer domain type. The lists grow as real types land; the boundaries do not move.
/// </summary>
public sealed class ArchitectureTests
{
    private static readonly Assembly MetatronAssembly = typeof(Metatron.EventEnvelope).Assembly;

    [Fact]
    public void Metatron_core_does_not_depend_on_its_sqlite_adapter()
    {
        var result = Types.InAssembly(MetatronAssembly)
            .That().ResideInNamespace("Metatron")
            .ShouldNot().HaveDependencyOn("Metatron.Sqlite")
            .GetResult();

        result.IsSuccessful.Should().BeTrue(
            "the pure foundation must stay storage-agnostic; persistence lives in Metatron.Sqlite (ADR-0001). Offenders: "
            + string.Join(", ", result.FailingTypeNames ?? []));
    }

    [Fact]
    public void Metatron_core_does_not_depend_on_the_adapter_vendor_stack()
    {
        // SQLite vendor types AND ZstdSharp (the zstd codec/archive backend, ADR-0007) are adapter-only: the
        // pure core defines IPayloadCodec as a port but never references a concrete vendor implementation.
        var result = Types.InAssembly(MetatronAssembly)
            .That().ResideInNamespace("Metatron")
            .ShouldNot().HaveDependencyOnAny("Microsoft.Data.Sqlite", "SQLitePCLRaw", "ZstdSharp")
            .GetResult();

        result.IsSuccessful.Should().BeTrue(
            "the foundation must not reference the adapter's vendor types; those belong to Metatron.Sqlite (ADR-0001/0007). Offenders: "
            + string.Join(", ", result.FailingTypeNames ?? []));
    }

    [Fact]
    public void Metatron_core_does_not_depend_on_its_testing_doubles()
    {
        var result = Types.InAssembly(MetatronAssembly)
            .That().ResideInNamespace("Metatron")
            .ShouldNot().HaveDependencyOn("Metatron.Testing")
            .GetResult();

        result.IsSuccessful.Should().BeTrue(
            "the foundation must not depend on its in-memory testing doubles — the dependency runs the other way (KER-5). Offenders: "
            + string.Join(", ", result.FailingTypeNames ?? []));
    }

    [Fact]
    public void Metatron_core_references_nothing_but_the_dotnet_runtime()
    {
        // No consumer domain type, adapter or vendor package may enter the core (ADR-0001). An allow-list over the
        // assembly's actual references catches all of them, including an assembly nobody thought to name, which a
        // deny-list of known names cannot. Each reference must resolve to the shared framework the tests run on.
        var runtimeDirectory = Path.GetFullPath(RuntimeEnvironment.GetRuntimeDirectory());

        var outsideTheRuntime = MetatronAssembly.GetReferencedAssemblies()
            .Where(reference => !ResolvesInto(reference, runtimeDirectory))
            .Select(reference => reference.FullName)
            .ToList();

        outsideTheRuntime.Should().BeEmpty(
            "Metatron is domain-agnostic and references only the .NET runtime, never a consumer, adapter or vendor assembly (ADR-0001)");
    }

    private static bool ResolvesInto(AssemblyName reference, string directory)
    {
        var location = Assembly.Load(reference).Location;
        return location.Length > 0
            && Path.GetFullPath(location).StartsWith(directory, StringComparison.OrdinalIgnoreCase);
    }
}
