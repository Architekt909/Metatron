using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The <see cref="IKeyProvider"/> contract (Metatron ADR-0001/ADR-0014), asserted over every provider
/// that can run on the current OS: a key is minted on first request per name, identical thereafter
/// (including across instances for durable providers), names are isolated, the requested size is
/// honored, and the OS-keystore providers refuse to construct on the wrong platform (fail closed, never
/// silently degrade). The macOS Keychain and Linux libsecret providers join the runnable set on their own
/// OS — their items live under a unique, self-purging test namespace (never the real service), so their
/// native flows are exercised for real when the suite runs there; on other platforms only their
/// wrong-platform fail-closed guard runs.
/// </summary>
/// <remarks>
/// <para>
/// <b>OS-keystore happy-path skip policy (ADR-0014).</b> On a headless SSH session or in CI the OS
/// keystore (Keychain / Secret Service) is locked or unreachable, causing <c>GetOrCreateKey</c> to
/// throw <see cref="CryptographicException"/> as designed. The happy-path contract tests skip
/// <i>with a reported reason</i> in that case — they are never silently green, and the fail-closed
/// contract is asserted by the skip probe itself (the probe catches and re-asserts the typed exception
/// and its message fragment before returning the skip flag). On an interactive developer machine —
/// where the keystore IS unlocked — the happy-path tests run and assert fully; nothing skips.
/// </para>
/// <para>
/// <b>xUnit v2 runtime-skip mechanism.</b> The three contract tests are <c>[SkippableTheory]</c>s
/// (<c>Xunit.SkippableFact</c> 1.5.61, MS-PL) with one row per provider runnable on this OS, so each provider passes,
/// fails or skips on its own. Only an OS-keystore row probes the keystore: it calls
/// <see cref="OsKeystoreAvailabilityProbe.ProbeKeystore"/>, which returns <c>(locked, reason)</c>, and
/// <c>Skip.If(locked, reason)</c> then throws a <c>SkipException</c> that the <c>Xunit.SkippableFact</c> test-case
/// runner records as Skipped — honoured by all adapters including VSTest/dotnet-test. The file-backed, in-memory and
/// delegate rows need no keystore and never skip. Static <c>[Fact(Skip = "…")]</c> is intentionally avoided: that
/// would suppress the tests universally, not conditionally on runtime state.
/// </para>
/// </remarks>
[Trait("Platform", "Windows")] // has a Windows-only branch: `scripts/test-full.cs --windows-only` runs this set on Windows
[Collection("OsKeystore")] // serialized with the other keystore-touching classes — one shared Secret Service / Keychain
public sealed class KeyProviderContractTests : IDisposable
{
    // A per-run namespace so the OS-keystore tests never collide with a real "Metatron" key or a prior
    // run's leftovers, and so cleanup can purge exactly what this run created.
    private static readonly string TestNamespace = "metatron-test-" + Guid.NewGuid().ToString("N")[..12];

    // The key names the contract tests below mint into a durable keystore (purged in Dispose).
    private static readonly string[] OsKeystoreKeyNames = ["alpha", "beta", "gamma", "persist", "revoke-target", "lookup-target", "metatron-scope-kek:lookup"];


    // One row per provider runnable on this OS; DurableProviderLabels leaves out the one that keeps keys in memory.
    public static TheoryData<string> RunnableProviderLabels => LabelsOf(RunnableProviders());

    public static TheoryData<string> DurableProviderLabels => LabelsOf(RunnableProviders().Where(p => p.Durable));

    [SkippableTheory]
    [MemberData(nameof(RunnableProviderLabels))]
    public void Every_runnable_provider_honors_the_key_contract(string label)
    {
        var runnable = RunnableProvider(label);
        SkipIfTheKeystoreIsLocked(runnable);

        using var dir = new TempDirectory("metatron-keys-");
        var provider = runnable.Factory(dir.Path);
        try
        {
            var first = provider.GetOrCreateKey("alpha");
            first.Should().HaveCount(32, $"{label}: default size is 32 bytes");
            provider.GetOrCreateKey("alpha").Should().Equal(first, $"{label}: the same name must return the same key forever");
            provider.GetOrCreateKey("beta").Should().NotEqual(first, $"{label}: names are isolated");
            provider.GetOrCreateKey("gamma", 16).Should().HaveCount(16, $"{label}: requested size is honored");

            var emptyName = () => provider.GetOrCreateKey("");
            emptyName.Should().Throw<ArgumentException>($"{label}: empty names are rejected");
        }
        finally
        {
            (provider as IDisposable)?.Dispose();
        }
    }

    [SkippableTheory]
    [MemberData(nameof(RunnableProviderLabels))]
    public void Revocable_providers_destroy_a_key_and_report_the_capability_honestly(string label)
    {
        // ADR-0061 across every runnable provider: the OS-keystore providers (DPAPI/Keychain/libsecret) are
        // revocable — RevokeKey destroys the key (a later GetOrCreateKey mints a NEW one) and is idempotent on
        // an absent key. InMemory, UnprotectedFile, and a destroy-less Delegate are honestly non-revocable. Each
        // provider's capability is stated here, not inferred from the provider, so a provider that lost its
        // revoke capability fails instead of passing as a non-revocable one.
        var runnable = RunnableProvider(label);
        SkipIfTheKeystoreIsLocked(runnable);

        using var dir = new TempDirectory("metatron-keys-");
        var provider = runnable.Factory(dir.Path);
        try
        {
            (provider is IRevocableKeyProvider { CanRevoke: true }).Should().Be(runnable.Revocable,
                $"{label}: reports its revoke capability honestly");

            if (provider is IRevocableKeyProvider { CanRevoke: true } revocable)
            {
                var first = provider.GetOrCreateKey("revoke-target");
                revocable.RevokeKey("revoke-target");
                provider.GetOrCreateKey("revoke-target").Should()
                    .NotEqual(first, $"{label}: revoke must DESTROY the key, so a fresh fetch mints a new, unrelated one");

                var revokeAbsent = () => revocable.RevokeKey("revoke-target-never-created");
                revokeAbsent.Should().NotThrow($"{label}: revoking an already-absent key is idempotent");
            }
        }
        finally
        {
            (provider as IDisposable)?.Dispose();
        }
    }

    [SkippableTheory]
    [MemberData(nameof(RunnableProviderLabels))]
    public void Every_runnable_provider_looks_up_a_key_without_creating_one(string label)
    {
        // ADR-0100, case C4: an absence probe is read-only. A name that was never created (or a name whose bytes could be
        // derived from it, for InMemory) reports false and creates nothing: no file, no key folder, no keystore item.
        // Once a key is created, the lookup returns exactly those bytes.
        var runnable = RunnableProvider(label);
        SkipIfTheKeystoreIsLocked(runnable);

        using var dir = new TempDirectory("metatron-keys-");
        var keyDirectory = Path.Combine(dir.Path, "never-created");
        var provider = (IKeyLookup)runnable.Factory(keyDirectory);
        try
        {
            provider.CanLookUp.Should().BeTrue($"{label}: every shipped provider offers lookup");

            provider.TryGetKey("lookup-absent", 32, out var absent).Should().BeFalse($"{label}: nothing was ever stored under this name");
            absent.Should().BeNull();
            Directory.Exists(keyDirectory).Should().BeFalse($"{label}: an absence probe must not create the key folder");

            foreach (var name in new[] { "lookup-target", "metatron-scope-kek:lookup" })
            {
                var created = provider.GetOrCreateKey(name, 32);
                provider.TryGetKey(name, 32, out var found).Should().BeTrue($"{label}: the key '{name}' exists now");
                found.Should().Equal(created, $"{label}: the lookup returns the key creation returned");
            }

            var emptyName = () => provider.TryGetKey("", 32, out _);
            emptyName.Should().Throw<ArgumentException>($"{label}: empty names are rejected");
        }
        finally
        {
            (provider as IDisposable)?.Dispose();
        }
    }

    [SkippableTheory]
    [MemberData(nameof(DurableProviderLabels))]
    public void File_backed_keys_survive_a_new_provider_instance(string label)
    {
        var runnable = RunnableProvider(label);
        SkipIfTheKeystoreIsLocked(runnable);

        using var dir = new TempDirectory("metatron-keys-");

        byte[] key;
        var writer = runnable.Factory(dir.Path);
        try { key = writer.GetOrCreateKey("persist"); }
        finally { (writer as IDisposable)?.Dispose(); }

        // A brand-new instance: durable providers re-read the OS keystore / file, never per-instance state.
        var reader = runnable.Factory(dir.Path);
        try { reader.GetOrCreateKey("persist").Should().Equal(key, $"{label}: keys are durable, not per-instance"); }
        finally { (reader as IDisposable)?.Dispose(); }
    }

    [Theory]
    [MemberData(nameof(FileKeyProviderLabels))]
    public void A_key_file_that_cannot_be_read_fails_the_lookup_closed_rather_than_reporting_it_absent(string label)
    {
        // ADR-0100, case C10: a key file held by another process without read sharing exists, so a lookup must throw. If it
        // reported absence, a reader would conclude the key is gone and could go provision a replacement.
        using var dir = new TempDirectory("metatron-keys-");
        var provider = (IKeyLookup)RunnableProvider(label).Factory(dir.Path);
        provider.GetOrCreateKey("held");
        var path = Path.Combine(dir.Path, "held.key");
        var before = File.ReadAllBytes(path);

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var act = () => provider.TryGetKey("held", 32, out _);
            act.Should().Throw<CryptographicException>().WithMessage($"*{path}*", "the failure names the file it could not read");
        }

        File.ReadAllBytes(path).Should().Equal(before, "a failed lookup changes nothing");

        // A key directory that is really a regular file: the read gets "path not found", but the path is misconfigured,
        // not missing, so this is not proof that the key is absent either.
        var notADirectory = Path.Combine(dir.Path, "not-a-directory");
        File.WriteAllBytes(notADirectory, [1]);
        var misconfigured = (IKeyLookup)RunnableProvider(label).Factory(notADirectory);
        var lookup = () => misconfigured.TryGetKey("db", 32, out _);
        lookup.Should().Throw<CryptographicException>().WithMessage($"*{notADirectory}*", "the failure names the bad path");
        File.ReadAllBytes(notADirectory).Should().Equal([(byte)1], "the file that was in the way is untouched");
    }

    [Fact]
    [SuppressMessage("Interoperability", "CA1416:Validate platform compatibility",
        Justification = "DpapiKeyProvider is only constructed behind the OperatingSystem.IsWindows() guard; the analyzer cannot see it.")]
    public void A_lookup_hit_with_unusable_key_material_is_refused_not_replaced_and_not_reported_absent()
    {
        // ADR-0100, case C11: a key that exists but is damaged is neither handed out at reduced strength nor reported
        // absent, which would hide the corruption.
        using var dir = new TempDirectory("metatron-keys-");

        var file = new UnprotectedFileKeyProvider(dir.Path);
        file.GetOrCreateKey("truncated");
        var truncatedPath = Path.Combine(dir.Path, "truncated.key");
        File.WriteAllBytes(truncatedPath, File.ReadAllBytes(truncatedPath)[..16]);
        var truncated = () => file.TryGetKey("truncated", 32, out _);
        truncated.Should().Throw<CryptographicException>();
        File.ReadAllBytes(truncatedPath).Should().HaveCount(16, "the damaged file stays for diagnosis; it is never replaced");

        var delegated = new DelegateKeyProvider(file.GetOrCreateKey, destroy: null, (_, _) => new byte[16]);
        var wrongLength = () => delegated.TryGetKey("k", 32, out _);
        wrongLength.Should().Throw<InvalidOperationException>().WithMessage("*16 bytes*'k'*32*");

        var vault = new LookupVault();
        vault.Put("sized", new byte[32]);
        using var cache = new CachingKeyProvider(vault.Provider());
        cache.TryGetKey("sized", 32, out _).Should().BeTrue();
        var wrongSize = () => cache.TryGetKey("sized", 16, out _);
        wrongSize.Should().Throw<CryptographicException>("a cached key of another size is refused, as a stored one is");
        cache.TryGetKey("sized", 32, out var stillThere).Should().BeTrue("the refusal left the cached key alone");
        stillThere.Should().HaveCount(32);

        if (OperatingSystem.IsWindows())
        {
            var dpapi = new DpapiKeyProvider(dir.Path);
            dpapi.GetOrCreateKey("damaged");
            var blobPath = Path.Combine(dir.Path, "damaged.key");
            File.WriteAllBytes(blobPath, [1, 2, 3]);
            var damaged = () => dpapi.TryGetKey("damaged", 32, out _);
            damaged.Should().Throw<CryptographicException>().WithMessage($"*{blobPath}*");
            File.ReadAllBytes(blobPath).Should().HaveCount(3);
        }
    }

    [Fact]
    public void The_unprotected_provider_stores_the_raw_key_in_its_file()
    {
        // The trade-off its name advertises: the raw file content IS the key. (That DPAPI stores a protected blob
        // instead is asserted in DpapiKeyProviderTests.)
        using var dir = new TempDirectory("metatron-keys-");

        var unprotectedKey = new UnprotectedFileKeyProvider(dir.Path).GetOrCreateKey("u");
        File.ReadAllBytes(Path.Combine(dir.Path, "u.key")).Should().Equal(unprotectedKey);
    }

    [Fact]
    public void A_key_name_that_is_not_a_legal_file_name_never_writes_outside_the_key_directory()
    {
        // A name carrying a path separator is stored under a hashed file name inside the key directory, the same mapping
        // the DPAPI provider uses; it can never be read as a path, so a traversal like "../" cannot place a key file
        // anywhere else.
        using var dir = new TempDirectory("metatron-keys-");
        var provider = new UnprotectedFileKeyProvider(Path.Combine(dir.Path, "keys"));

        provider.GetOrCreateKey("../escaped");

        Directory.GetFiles(dir.Path).Should().BeEmpty("nothing is written beside the key directory");
        Directory.GetFiles(Path.Combine(dir.Path, "keys")).Select(Path.GetFileName).Should().ContainSingle()
            .Which.Should().StartWith("mtkek-");
    }

    [Fact]
    public void A_truncated_key_file_fails_closed_rather_than_silently_weakening_encryption()
    {
        using var dir = new TempDirectory("metatron-keys-");
        var provider = new UnprotectedFileKeyProvider(dir.Path);

        // Mint a real 32-byte key, then chop the file in half to model a torn/tampered key. Reading it back must
        // FAIL CLOSED, never hand out a 16-byte key that silently halves the HMAC/encryption strength (ADR-0014).
        provider.GetOrCreateKey("k").Should().HaveCount(32);
        var path = Path.Combine(dir.Path, "k.key");
        File.WriteAllBytes(path, File.ReadAllBytes(path)[..16]);

        var act = () => provider.GetOrCreateKey("k");
        act.Should().Throw<CryptographicException>("a truncated key must fail closed, not silently downgrade strength");
    }

    [Fact]
    [SuppressMessage("Interoperability", "CA1416:Validate platform compatibility",
        Justification = "Constructing on the WRONG platform is the point: this test asserts the providers' own fail-closed platform guards.")]
    public void Os_keystore_providers_refuse_to_construct_on_the_wrong_platform()
    {
        if (!OperatingSystem.IsMacOS())
        {
            var mac = () => new MacKeychainKeyProvider();
            mac.Should().Throw<PlatformNotSupportedException>("the Keychain only exists on macOS");
        }

        if (!OperatingSystem.IsLinux())
        {
            var linux = () => new LibsecretKeyProvider();
            linux.Should().Throw<PlatformNotSupportedException>("the Secret Service only exists on Linux");
        }

        if (!OperatingSystem.IsWindows())
        {
            // DPAPI is Windows-only, so its ctor must fail closed off-Windows just like the peers above
            // — not construct successfully and then throw deep inside DPAPI at the first key access.
            var windows = () => new DpapiKeyProvider(Path.Combine(Path.GetTempPath(), "metatron-dpapi-guard"));
            windows.Should().Throw<PlatformNotSupportedException>("DPAPI only exists on Windows");
        }
    }

    /// <summary>
    /// Fail-closed verification (Metatron ADR-0014): with no reachable Secret Service the Linux
    /// provider must THROW, never silently fall back to weaker storage. Forces "no keyring" by pointing D-Bus
    /// at a dead address, so it is deterministic regardless of any ambient keyring. Its own on-demand tier
    /// (<c>Category=FailClosed</c>) because it must run in an isolated process — it perturbs the D-Bus address
    /// and trips libsecret's connection, which would contaminate the happy-path tests if they shared a run.
    /// </summary>
    [Fact]
    [Trait("Category", "FailClosed")]
    [SuppressMessage("Interoperability", "CA1416:Validate platform compatibility",
        Justification = "LibsecretKeyProvider is only constructed behind the OperatingSystem.IsLinux() guard; the analyzer cannot see it.")]
    public void Libsecret_fails_closed_without_a_secret_service()
    {
        if (!OperatingSystem.IsLinux())
            return; // libsecret is Linux-only; this fail-closed check runs in the FailClosed tier on Linux.

        // Point D-Bus at a dead address so libsecret cannot reach any keyring, even one running ambiently. This
        // MUST go through NativeEnv.Set: libsecret/GDBus reads DBUS_SESSION_BUS_ADDRESS via native getenv, and on
        // Linux .NET's Environment.SetEnvironmentVariable does not update the native environment, so without the
        // native setenv the provider connects to the real bus and never reaches the fail-closed path.
        // Relies on this being the FIRST libsecret use in the process (Category=FailClosed runs it isolated), since
        // GDBus caches the session-bus connection process-wide once established.
        var original = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        NativeEnv.Set("DBUS_SESSION_BUS_ADDRESS", "unix:path=/metatron/no-such-secret-service");
        try
        {
            using var provider = new LibsecretKeyProvider($"org.metatron.test.{TestNamespace}");
            var act = () => provider.GetOrCreateKey("probe");
            act.Should().Throw<CryptographicException>(
                "no Secret Service must fail closed — never silently degrade to weaker storage");

            // The lookup shares the path that reports the GError: an unreachable keystore must not read as absence
            // (ADR-0100, case C9), because a caller that believes the key is gone may go provision a replacement.
            var lookup = () => provider.TryGetKey("probe", 32, out _);
            lookup.Should().Throw<CryptographicException>("no Secret Service must not be reported as an absent key");
        }
        finally
        {
            NativeEnv.Restore("DBUS_SESSION_BUS_ADDRESS", original);
        }
    }

    // A provider the contract runs against: how to build it over a key directory, whether it can revoke, whether its
    // keys outlive the instance, and whether it needs the OS keystore (the only kind that can be locked).
    private sealed record Runnable(
        string Label, Func<string, IKeyProvider> Factory, bool Revocable, bool Durable, bool NeedsOsKeystore);

    [SuppressMessage("Interoperability", "CA1416:Validate platform compatibility",
        Justification = "Each OS-specific provider lambda is only YIELDED behind its OperatingSystem.Is* guard; the analyzer cannot see the guard flow into the lambda.")]
    private static IEnumerable<Runnable> RunnableProviders()
    {
        yield return new("InMemory", _ => new InMemoryKeyProvider(), Revocable: false, Durable: false, NeedsOsKeystore: false);
        yield return new("UnprotectedFile", dir => new UnprotectedFileKeyProvider(dir), Revocable: false, Durable: true, NeedsOsKeystore: false);
        // DelegateKeyProvider (ADR-0031) wrapping the file provider's method group: it must honor the FULL
        // contract — including durability across instances — because the bytes come from the durable file store.
        // It is given a lookup over the same file store, so the lookup rows below run on it too.
        yield return new("Delegate", dir =>
            {
                var file = new UnprotectedFileKeyProvider(dir);
                return new DelegateKeyProvider(file.GetOrCreateKey, destroy: null, (name, size) => file.TryGetKey(name, size, out var key) ? key : null);
            },
            Revocable: false, Durable: true, NeedsOsKeystore: false);
        // DPAPI needs no probe: the current-user scope is always reachable on Windows.
        if (OperatingSystem.IsWindows())
            yield return new("Dpapi", dir => new DpapiKeyProvider(dir), Revocable: true, Durable: true, NeedsOsKeystore: false);
        if (OperatingSystem.IsMacOS())
            yield return new("MacKeychain", _ => new MacKeychainKeyProvider(TestNamespace), Revocable: true, Durable: true, NeedsOsKeystore: true);
        if (OperatingSystem.IsLinux())
        {
            // The first mint takes its lock in a folder inside the directory the test hands the factory, which the test
            // deletes.
            yield return new("Libsecret", dir => new LibsecretKeyProvider($"org.metatron.test.{TestNamespace}", new MintLockLocation(Path.Combine(dir, "mint-locks"), LegacyDirectory: null)),
                Revocable: true, Durable: true, NeedsOsKeystore: true);
        }
    }

    private static Runnable RunnableProvider(string label) => RunnableProviders().Single(p => p.Label == label);

    // The providers that keep each key in a file in the key directory, whose lookup is an OS file read.
    public static TheoryData<string> FileKeyProviderLabels =>
        LabelsOf(RunnableProviders().Where(p => p.Label is "UnprotectedFile" or "Dpapi"));

    private static TheoryData<string> LabelsOf(IEnumerable<Runnable> providers)
    {
        var labels = new TheoryData<string>();
        foreach (var provider in providers)
            labels.Add(provider.Label);
        return labels;
    }

    // Only an OS-keystore row can find its keystore locked. If it is, the probe asserts the fail-closed
    // CryptographicException contract (ADR-0014) and returns (true, reason); Skip.If then records the row as Skipped
    // with that reason. Every other row runs in full on every machine.
    private static void SkipIfTheKeystoreIsLocked(Runnable runnable)
    {
        if (!runnable.NeedsOsKeystore)
            return;

        var (locked, reason) = OsKeystoreAvailabilityProbe.ProbeKeystore(TestNamespace);
        Skip.If(locked, reason);
    }

    // xUnit news up this class once per test, so Dispose runs after each — a best-effort purge of anything
    // the OS-keystore providers wrote to the real Keychain / Secret Service (file-backed providers clean
    // themselves via TempDirectory). Items live under the unique TestNamespace, never the real "Metatron"
    // service, so a missed purge can never touch a consumer's actual keys.
    public void Dispose() =>
        KeystoreCleanup.Purge(TestNamespace, $"org.metatron.test.{TestNamespace}", OsKeystoreKeyNames);
}
