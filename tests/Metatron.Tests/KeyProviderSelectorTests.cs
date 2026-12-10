using FluentAssertions;
using Metatron;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Xunit;

namespace Metatron.Tests;

/// <summary>
/// Unit tests for <see cref="KeyProviderSelector"/> (Metatron ADR-0083). The posture is passed EXPLICITLY (never
/// via a process-global env var) so these stay deterministic under xUnit's parallel runner. The OS-native branches
/// self-select by <see cref="OperatingSystem"/>, so each branch is covered on the machine that runs it: DPAPI on
/// Windows (`scripts/test-full.cs --windows-only` runs the Windows-only set; this class carries the trait), libsecret
/// on Linux, the Keychain on macOS. There is no CI (see CONTRIBUTING and scripts/test-full.*). Every returned provider
/// is disposed via
/// <see cref="DisposableProvider"/> because the libsecret provider owns a native handle.
/// </summary>
[Trait("Platform", "Windows")] // has a Windows-only branch: `scripts/test-full.cs --windows-only` runs this set on Windows
public sealed class KeyProviderSelectorTests
{
    [Fact]
    public void Unprotected_posture_returns_the_file_provider_on_every_os()
    {
        using var dir = new TempDirectory("metatron-keysel-", create: true);
        using var provider = Choose(dir.Path, KeyProviderSelector.UnprotectedPosture);
        provider.Value.Should().BeOfType<UnprotectedFileKeyProvider>();
    }

    [Fact]
    public void Default_posture_selects_the_os_native_keystore()
    {
        using var dir = new TempDirectory("metatron-keysel-", create: true);
        using var provider = Choose(dir.Path, posture: null);
        provider.Value.Should().BeOfType(OsNativeProviderType());
    }

    // Only the exact token "unprotected" (case/space-insensitive) opts into the insecure provider; any other value
    // must fall through to the OS keystore, so a typo can never silently weaken the at-rest posture.
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("dpapi")]
    [InlineData("keychain")]
    [InlineData("unprotected-ish")]
    public void A_non_unprotected_posture_falls_through_to_the_os_keystore(string posture)
    {
        using var dir = new TempDirectory("metatron-keysel-", create: true);
        using var provider = Choose(dir.Path, posture);
        provider.Value.Should().BeOfType(OsNativeProviderType(), "any posture other than \"unprotected\" selects the OS keystore");
    }

    [Fact]
    public void Unprotected_posture_is_case_and_whitespace_insensitive()
    {
        using var dir = new TempDirectory("metatron-keysel-", create: true);
        using var provider = Choose(dir.Path, "  Unprotected ");
        provider.Value.Should().BeOfType<UnprotectedFileKeyProvider>();
    }

    [Fact]
    public void A_blank_key_directory_is_rejected()
    {
        var act = () => KeyProviderSelector.Select(
            new KeyProviderSelectorOptions { KeyDirectory = " ", Posture = KeyProviderSelector.UnprotectedPosture });
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Null_options_are_rejected()
    {
        var act = () => KeyProviderSelector.Select(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Describe_names_the_unprotected_posture()
    {
        KeyProviderSelector
            .Describe(new KeyProviderSelectorOptions { KeyDirectory = "x", Posture = KeyProviderSelector.UnprotectedPosture })
            .Should().Be("unprotected-file (posture=\"unprotected\")");
    }

    [Fact]
    public void Describe_names_the_os_keystore_and_its_namespace_for_the_default_posture()
    {
        var description = KeyProviderSelector.Describe(new KeyProviderSelectorOptions
        {
            KeyDirectory = "x",
            MacKeychainService = "Acme",
            LinuxSecretSchema = "com.acme.keys",
        });

        if (OperatingSystem.IsWindows())
            description.Should().Be("windows-dpapi");
        else if (OperatingSystem.IsMacOS())
            description.Should().Be("macos-keychain (service=Acme)");
        else if (OperatingSystem.IsLinux())
            description.Should().Be("linux-libsecret (schema=com.acme.keys)");
    }

    // THE invariant the whole cross-platform surface must protect: on Windows the selector must derive the
    // BYTE-IDENTICAL key a direct DpapiKeyProvider(dir) would — a live encrypted store's decryptability depends on
    // it. The rest of the suite runs under the unprotected posture (hermetic), so without this the DPAPI path has
    // no gate, and a future selector bug (wrong directory, an accidental ScopedKeyProvider wrap that rewrites the
    // key name) would pass every other test and orphan a live store on the next deploy.
    [Fact]
    public void On_windows_the_selector_derives_the_same_key_as_a_direct_dpapi_provider()
    {
        if (!OperatingSystem.IsWindows())
            return; // DPAPI is Windows-only; the OS-native-provider test covers macOS/Linux.

        using var dir = new TempDirectory("metatron-keysel-", create: true);
        var viaDirect = new DpapiKeyProvider(dir.Path).GetOrCreateKey("selector-probe", 32);

        using var viaSelector = Choose(dir.Path, posture: null);
        viaSelector.Value.GetOrCreateKey("selector-probe", 32)
            .Should().Equal(viaDirect, "the OS-selected provider must produce the same DPAPI key as a direct provider");
    }

    // Hermetic on EVERY OS: the unprotected branch must key off the SAME directory a direct provider would, so a
    // wrong-directory bug (or an accidental wrap) in Select's unprotected branch can't hide behind a type check.
    [Fact]
    public void The_unprotected_branch_derives_the_same_key_as_a_direct_unprotected_provider()
    {
        using var dir = new TempDirectory("metatron-keysel-", create: true);
        var viaDirect = new UnprotectedFileKeyProvider(dir.Path).GetOrCreateKey("selector-probe", 32);

        using var viaSelector = Choose(dir.Path, KeyProviderSelector.UnprotectedPosture);
        viaSelector.Value.GetOrCreateKey("selector-probe", 32)
            .Should().Equal(viaDirect, "the unprotected branch must key off the directory the caller passed");
    }

    // The LogSink must reach the unprotected provider, or every migrated consumer silently loses the one-time
    // runtime insecurity warning (ADR-0040) — the exact "accidental production wiring" signal. Deleting the
    // forwarding would keep every OTHER test green, so this is the only guard on it.
    [Fact]
    public void The_unprotected_provider_receives_the_log_sink_so_its_insecurity_warning_can_surface()
    {
        using var dir = new TempDirectory("metatron-keysel-", create: true);
        var sink = new InMemoryLogSink();

        var provider = KeyProviderSelector.Select(new KeyProviderSelectorOptions
        {
            KeyDirectory = dir.Path,
            Posture = KeyProviderSelector.UnprotectedPosture,
            LogSink = sink,
        });
        provider.GetOrCreateKey("warn-probe", 32); // first key use fires the one-time warning

        sink.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning)
            .Which.Message.Should().Contain(dir.Path, "the insecurity warning names the exposed key directory");
    }

    [Fact]
    public void Describe_rejects_null_options()
    {
        var act = () => KeyProviderSelector.Describe(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    // Null namespaces must surface the providers' OWN default constants — the compile-time drift gate (paired with
    // Describe referencing those same consts) that keeps the diagnostic honest if a provider default ever changes.
    [Fact]
    public void Describe_names_the_provider_default_namespace_when_none_is_given()
    {
        var description = KeyProviderSelector.Describe(new KeyProviderSelectorOptions { KeyDirectory = "x" });
        if (OperatingSystem.IsWindows())
            description.Should().Be("windows-dpapi");
        else if (OperatingSystem.IsMacOS())
            description.Should().Be($"macos-keychain (service={MacKeychainKeyProvider.DefaultService})");
        else if (OperatingSystem.IsLinux())
            description.Should().Be($"linux-libsecret (schema={LibsecretKeyProvider.DefaultSchemaName})");
    }

    // The OS-native provider the selector must pick on this machine.
    private static Type OsNativeProviderType()
    {
        if (OperatingSystem.IsWindows())
            return typeof(DpapiKeyProvider);
        if (OperatingSystem.IsMacOS())
            return typeof(MacKeychainKeyProvider);
        if (OperatingSystem.IsLinux())
            return typeof(LibsecretKeyProvider);
        throw new PlatformNotSupportedException("the key-provider selector tests run on Windows, macOS and Linux");
    }

    // Wraps Select()'s result so every test disposes it deterministically (the libsecret provider owns a native
    // schema handle) without a per-test try/finally.
    private static DisposableProvider Choose(string keyDirectory, string? posture) =>
        new(KeyProviderSelector.Select(new KeyProviderSelectorOptions { KeyDirectory = keyDirectory, Posture = posture }));

    private sealed class DisposableProvider(IKeyProvider value) : IDisposable
    {
        public IKeyProvider Value { get; } = value;

        public void Dispose() => (Value as IDisposable)?.Dispose();
    }

}
