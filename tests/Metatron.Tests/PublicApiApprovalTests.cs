using System.Reflection;
using Metatron.Sqlite;
using Metatron.Testing;
using PublicApiGenerator;

namespace Metatron.Tests;

/// <summary>
/// Public-API approval (Metatron ADR-0003): the shipped public surface of each packaged LIBRARY is
/// snapshotted to a committed golden. Any add/remove/signature change to a public type or member fails
/// this test until the golden is deliberately re-baselined (METATRON_REBASELINE=1) — so no consumer-facing
/// API drift ever ships by accident, even on the 0.x line. Uses the standard PublicApiGenerator fed through
/// the repo's GoldenFile mechanism. Metatron.Tool is a CLI app with no library surface, so it is out of scope.
/// </summary>
public sealed class PublicApiApprovalTests
{
    // Assembly-level attributes are excluded: they carry the package version + the IsTrimmable/IsAotCompatible
    // markers, which would churn the golden on every bump. We care about the TYPE/member surface, not metadata.
    private static readonly ApiGeneratorOptions Options = new() { IncludeAssemblyAttributes = false };

    // Normalize to LF so the comparison is byte-stable across OSes (the golden is committed eol=lf), matching
    // the cross-platform determinism posture of the replay-oracle goldens.
    private static string PublicApi(Assembly assembly) =>
        assembly.GeneratePublicApi(Options).Replace("\r\n", "\n", StringComparison.Ordinal);

    [Fact]
    public void Metatron_core_public_api_is_unchanged() =>
        GoldenFile.VerifyText("public-api-metatron.txt", PublicApi(typeof(EventEnvelope).Assembly));

    [Fact]
    public void Metatron_sqlite_public_api_is_unchanged() =>
        GoldenFile.VerifyText("public-api-metatron-sqlite.txt", PublicApi(typeof(SqliteEventStore).Assembly));

    [Fact]
    public void Metatron_testing_public_api_is_unchanged() =>
        GoldenFile.VerifyText("public-api-metatron-testing.txt", PublicApi(typeof(InMemoryEventLog).Assembly));
}
