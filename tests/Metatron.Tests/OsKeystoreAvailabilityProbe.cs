using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Metatron.Sqlite;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Runtime OS-keystore availability probe for the tests that need a real OS keystore (ADR-0014):
/// <see cref="KeyProviderContractTests"/>, <see cref="ScopedKeyProviderOsKeystoreTests"/> and
/// <see cref="LibsecretMintRaceTests"/>. It decides whether such a test runs or skips with a reason.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists.</b> On a headless SSH session or in CI the OS keystore (macOS Keychain / Linux
/// Secret Service) is locked or unreachable. The providers correctly throw
/// <see cref="CryptographicException"/> when called in that state — that is the fail-closed contract
/// (ADR-0014). The happy-path key-contract tests call <see cref="ProbeKeystore"/> at entry: the probe
/// attempts a real <c>GetOrCreateKey</c> call; if it succeeds the test runs in full; if it throws the
/// probe (a) asserts the fail-closed <see cref="CryptographicException"/> is well-formed, then
/// (b) returns <c>(true, reason)</c> so the caller can pass that to <c>Skip.If</c>
/// (<see cref="Xunit.SkippableFact"/> — the runner-honoured v2 mechanism).
/// </para>
/// <para>
/// <b>Why Xunit.SkippableFact, not a message token.</b> An exception whose <c>Message</c> starts with
/// <c>"$XunitDynamicSkip$"</c> (the internal <c>Xunit.Sdk.DynamicSkipToken.Value</c>) is honoured only by the
/// in-process xUnit runner: the VSTest/dotnet-test adapter does not inspect exception messages for it, so on a
/// headless Linux or macOS machine such a skip is recorded as a failure. Xunit.SkippableFact wires a custom
/// <c>ITestCaseRunner</c> that catches <c>SkipException</c> and records the result as Skipped at the framework
/// level, which every adapter honours.
/// </para>
/// <para>
/// <b>What does NOT skip.</b> On Windows (DPAPI), macOS with an unlocked Keychain, and Linux with a
/// running Secret Service the probe succeeds, the probe key is cleaned up, and
/// <c>ProbeKeystore</c> returns <c>(false, "")</c> — the caller's <c>Skip.If(false, …)</c> is a
/// no-op and the test runs in full.
/// </para>
/// </remarks>
internal static class OsKeystoreAvailabilityProbe
{
    // Probe key name: kept outside the per-test OsKeystoreKeyNames list so it does not interfere with
    // the happy-path test's own key set; the service/schema uses the same per-run TestNamespace so it
    // is cleaned up by the same Dispose path.
    private const string ProbeKeyName = "probe-availability";

    /// <summary>
    /// Probes the OS keystore native to the current platform and returns whether the calling test
    /// should be skipped.
    /// </summary>
    /// <param name="testNamespace">
    /// The per-run namespace used by the calling test class; the probe key lives under the same
    /// throwaway namespace so it is purged by the class's <c>Dispose</c> path.
    /// </param>
    /// <returns>
    /// <c>(false, "")</c> when the keystore is reachable — the caller should proceed normally.
    /// <c>(true, reason)</c> when the keystore is locked or unreachable — the caller should pass
    /// these to <c>Skip.If(locked, reason)</c>. Before returning <c>true</c> the probe asserts the
    /// fail-closed <see cref="CryptographicException"/> contract (ADR-0014) so that contract is
    /// verified at skip time, not silently waived.
    /// </returns>
    [SuppressMessage("Interoperability", "CA1416:Validate platform compatibility",
        Justification = "Each OS-specific branch is guarded by OperatingSystem.Is*(); the analyzer cannot see the guard flow.")]
    internal static (bool Locked, string Reason) ProbeKeystore(string testNamespace)
    {
        // Only OS-keystore providers can be locked; InMemory / UnprotectedFile / DPAPI run anywhere.
        // On Windows DPAPI is always reachable for the current-user scope — no probe needed there.
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
            return (false, "");

        if (OperatingSystem.IsMacOS())
            return RunProbe(
                probe: () =>
                {
                    var provider = new MacKeychainKeyProvider(testNamespace);
                    var key = provider.GetOrCreateKey(ProbeKeyName);

                    // Clean up the probe key from the Keychain immediately so it doesn't linger.
                    KeystoreCleanup.Purge(testNamespace, $"org.metatron.test.{testNamespace}", [ProbeKeyName]);
                    return key;
                },
                lockedDescription: "macOS Keychain",
                unlockedHint: "an interactive macOS login session with the login keychain unlocked");

        // OperatingSystem.IsLinux() is true at this point (the early-return above handles the neither-case).
        return RunProbe(
            probe: () =>
            {
                // The first mint takes its lock in a folder of the probe's own, deleted with it.
                using var mintLocks = new TempDirectory("metatron-probe-mintlock-");
                var provider = new LibsecretKeyProvider($"org.metatron.test.{testNamespace}", new MintLockLocation(mintLocks.Path, LegacyDirectory: null));
                var key = provider.GetOrCreateKey(ProbeKeyName);
                provider.Dispose();

                // Clean up the probe key from the Secret Service immediately.
                KeystoreCleanup.Purge(testNamespace, $"org.metatron.test.{testNamespace}", [ProbeKeyName]);
                return key;
            },
            lockedDescription: "Linux Secret Service (libsecret)",
            unlockedHint: "a session with a running gnome-keyring / Secret Service daemon");
    }

    // Runs the probe delegate. On CryptographicException: asserts the fail-closed contract (type +
    // "failing closed" message fragment, ADR-0014) and returns (true, reason) so the caller can pass
    // it to Skip.If. On success: returns (false, "") so the caller runs its full assertions.
    private static (bool Locked, string Reason) RunProbe(
        Func<byte[]> probe, string lockedDescription, string unlockedHint)
    {
        try
        {
            probe();
            return (false, "");
        }
        catch (CryptographicException ex)
        {
            // Assert the fail-closed contract before treating this as a skip condition. Both providers
            // include "failing closed" in their message; see LibsecretKeyProvider.Native.ThrowIfError
            // and MacKeychainKeyProvider.GetOrCreateKey. This makes the fail-closed contract an active
            // assertion at skip time, not just an observation from a headless run.
            ex.Message.Should().ContainEquivalentOf("failing closed",
                $"a locked/unavailable {lockedDescription} must throw CryptographicException with a " +
                "'failing closed' message fragment (ADR-0014 fail-closed contract)");

            var reason =
                $"OS keystore ({lockedDescription}) is locked or unavailable on this machine — " +
                $"e.g. a headless SSH session or a CI runner. The happy-path key round-trip requires " +
                $"{unlockedHint}. " +
                $"The fail-closed contract (CryptographicException with 'failing closed' message) has " +
                $"been asserted by the availability probe before this skip was issued " +
                $"(ADR-0014; KeyProviderContractTests.Libsecret_fails_closed_without_a_secret_service " +
                $"covers the Linux FailClosed tier separately).";

            return (true, reason);
        }
    }
}
