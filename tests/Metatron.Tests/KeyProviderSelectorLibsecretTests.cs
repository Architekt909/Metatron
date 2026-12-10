using System.Diagnostics.CodeAnalysis;
using Metatron.Sqlite;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// <see cref="KeyProviderSelector.Select"/> on Linux builds the libsecret provider with the schema the options name, not
/// the default one. Proven through the real Secret Service: a key minted under a custom schema by a provider constructed
/// directly reads back, byte for byte, through the provider the selector builds from options naming that schema. A
/// selector that dropped the schema would look under the default and find no key.
/// </summary>
/// <remarks>
/// Linux only, and only with an unlocked Secret Service. Elsewhere, or on a headless machine whose Secret Service is
/// locked or missing, it skips with its reason (the availability probe asserts the fail-closed contract before it
/// reports the skip), exactly as the other Secret Service tests do. The schema is unique to the run and its item is
/// purged afterwards, so it never touches a real key, and the mint takes its lock in the test's temp directory.
/// </remarks>
[Collection("OsKeystore")] // serialized with the other keystore-touching classes — one shared Secret Service
public sealed class KeyProviderSelectorLibsecretTests : IDisposable
{
    private static readonly string TestNamespace = "metatron-selector-" + Guid.NewGuid().ToString("N")[..12];
    private static readonly string CustomSchema = $"org.metatron.test.{TestNamespace}";
    private const string KeyName = "selector-schema";

    [SkippableFact]
    [SuppressMessage("Interoperability", "CA1416:Validate platform compatibility",
        Justification = "LibsecretKeyProvider is constructed only after the Skip.IfNot(OperatingSystem.IsLinux()) guard; the analyzer cannot see the guard through Skip.")]
    public void A_key_minted_under_a_custom_schema_reads_back_through_the_selector_given_that_schema()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "the libsecret provider exists only on Linux.");
        var (locked, reason) = OsKeystoreAvailabilityProbe.ProbeKeystore(TestNamespace);
        Skip.If(locked, reason);

        using var dir = new TempDirectory("metatron-keysel-libsecret-", create: true);
        byte[] minted;
        using (var direct = new LibsecretKeyProvider(CustomSchema, new MintLockLocation(Path.Combine(dir.Path, "mint-locks"), LegacyDirectory: null)))
            minted = direct.GetOrCreateKey(KeyName);

        var selected = KeyProviderSelector.Select(new KeyProviderSelectorOptions { KeyDirectory = dir.Path, LinuxSecretSchema = CustomSchema });
        try
        {
            var lookup = selected.Should().BeOfType<LibsecretKeyProvider>().Which;
            lookup.TryGetKey(KeyName, minted.Length, out var found).Should().BeTrue("the selector must look under the schema the options named");
            found.Should().Equal(minted);
        }
        finally
        {
            (selected as IDisposable)?.Dispose();
        }
    }

    public void Dispose() => KeystoreCleanup.Purge(TestNamespace, CustomSchema, [KeyName]);
}
