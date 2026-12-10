using System.Diagnostics.CodeAnalysis;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The cross-platform HARDWARE gate for project isolation (Metatron ADR-0076): a
/// <see cref="ScopedKeyProvider"/> over the REAL OS keystore native to the current platform proves that two
/// scopes mint two distinct, durable keystore entries — Windows DPAPI here, and macOS Keychain / Linux
/// libsecret when run on that hardware. This is the only tier that
/// proves the scoped name (a 70-char <c>mtks1-…</c>) is a valid identifier where it physically lands — a
/// keystore that rejected the name, or folded two scopes onto one entry, would fail HERE, not in a simulation.
/// </summary>
/// <remarks>
/// Skip policy mirrors <see cref="KeyProviderContractTests"/>: on a headless/locked keystore (CI, SSH without
/// an unlocked login keychain) the OS providers throw the fail-closed <see cref="System.Security.Cryptography.CryptographicException"/>,
/// which <see cref="OsKeystoreAvailabilityProbe.ProbeKeystore"/> asserts before reporting a skip — never silently
/// green. On Windows DPAPI is always reachable, so this runs unconditionally there. The scoped keystore
/// entries live under a unique per-run namespace and are purged on dispose.
/// </remarks>
[Trait("Platform", "Windows")] // has a Windows-only branch: `scripts/test-full.cs --windows-only` runs this set on Windows
[Collection("OsKeystore")] // serialized with the other keystore-touching classes — one shared Secret Service / Keychain
public sealed class ScopedKeyProviderOsKeystoreTests : IDisposable
{
    // A per-run keystore namespace so these never collide with a real key or a prior run's leftovers, and so
    // cleanup purges exactly what this run created (mirrors KeyProviderContractTests).
    private static readonly string TestNamespace = "metatron-scoped-" + Guid.NewGuid().ToString("N")[..12];

    private const string KeyName = "metatron-chain";


    // The scoped keystore identifiers the test creates (account on macOS, attribute value on libsecret), purged
    // in Dispose. Deterministic, so cleanup can name them exactly.
    private static readonly string ScopedA = KeyNameScope.Resolve("projectA", KeyName);
    private static readonly string ScopedB = KeyNameScope.Resolve("projectB", KeyName);

    [SkippableFact]
    [SuppressMessage("Interoperability", "CA1416:Validate platform compatibility",
        Justification = "Each OS-keystore provider is only YIELDED behind its OperatingSystem.Is* guard; the analyzer cannot see the guard flow into the lambda.")]
    public void Two_scopes_isolate_projects_on_the_real_os_keystore()
    {
        // Probe the OS keystore; a locked/unavailable one asserts the fail-closed contract and skips with a
        // reason (runner-honoured), never silently green. On Windows DPAPI the probe is a no-op and this runs.
        var (locked, reason) = OsKeystoreAvailabilityProbe.ProbeKeystore(TestNamespace);
        Skip.If(locked, reason);

        foreach (var (label, factory) in RunnableOsKeystoreProviders())
        {
            using var dir = new TempDirectory("metatron-scoped-keys-");

            // Two scopes over the SAME backing keystore (same DPAPI directory / same Keychain service / same
            // libsecret schema), so the ScopedKeyProvider's scope is the ONLY isolator — not two unrelated stores.
            var providerA = factory(dir.Path);
            var providerB = factory(dir.Path);
            try
            {
                var a = new ScopedKeyProvider(providerA, "projectA");
                var b = new ScopedKeyProvider(providerB, "projectB");

                var keyA = a.GetOrCreateKey(KeyName);
                var keyB = b.GetOrCreateKey(KeyName);

                keyA.Should().HaveCount(32, $"{label}: default key size is 32 bytes");
                keyB.Should().NotEqual(keyA,
                    $"{label}: two project scopes must mint DISTINCT keys on the real OS keystore (project isolation)");
                a.GetOrCreateKey(KeyName).Should().Equal(keyA, $"{label}: the same scope returns the same key");

                // Durability: a brand-new scoped provider over the same backing keystore re-reads the SAME bytes
                // for the SAME scope — the scoped name is stable across instances, not per-instance state.
                var aReader = factory(dir.Path);
                try
                {
                    new ScopedKeyProvider(aReader, "projectA").GetOrCreateKey(KeyName).Should()
                        .Equal(keyA, $"{label}: scoped keys are durable across provider instances");
                }
                finally
                {
                    (aReader as IDisposable)?.Dispose();
                }
            }
            finally
            {
                (providerA as IDisposable)?.Dispose();
                (providerB as IDisposable)?.Dispose();
            }
        }
    }

    [SuppressMessage("Interoperability", "CA1416:Validate platform compatibility",
        Justification = "Each OS-specific provider lambda is only YIELDED behind its OperatingSystem.Is* guard; the analyzer cannot see the guard flow into the lambda.")]
    private static IEnumerable<(string Label, Func<string, IKeyProvider> Factory)> RunnableOsKeystoreProviders()
    {
        // Only the REAL OS keystores — the target of this gate. The same backing identity per OS (directory / service /
        // schema), so wrapping two scopes over it isolates purely on the scope.
        if (OperatingSystem.IsWindows())
            yield return ("Dpapi", dir => new DpapiKeyProvider(dir));
        if (OperatingSystem.IsMacOS())
            yield return ("MacKeychain", _ => new MacKeychainKeyProvider(TestNamespace));
        if (OperatingSystem.IsLinux())
            // The first mint takes its lock in a folder inside the directory the test hands the factory, which the test
            // deletes.
            yield return ("Libsecret", dir => new LibsecretKeyProvider($"org.metatron.test.{TestNamespace}", new MintLockLocation(Path.Combine(dir, "mint-locks"), LegacyDirectory: null)));
    }

    // Best-effort purge of the scoped entries from the real Keychain / Secret Service (DPAPI files clean
    // themselves via TempDirectory). Items live under the unique TestNamespace, never the real service.
    public void Dispose() =>
        KeystoreCleanup.Purge(TestNamespace, $"org.metatron.test.{TestNamespace}", [ScopedA, ScopedB]);
}
