using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Metatron.Sqlite;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// A libsecret revoke, lookup and first mint while the collections of the Secret Service are locked. A search that finds
/// no item under the name does not prove the key gone or absent then, because a locked collection may hide its items
/// from search, so each of the three refuses. With every collection unlocked, a revoke of a name with no item returns.
/// The fact locks every collection of its session's Secret Service and leaves them locked, so it runs only in a session
/// of its own, where METATRON_TEST_LOCKED_COLLECTION is 1.
/// </summary>
[Collection("OsKeystore")] // the fact talks to the real Secret Service, which the keystore classes share
public sealed class KeyProviderHiddenKeyHeldProofs
{
    // Set to 1 only in the keystore job's session that runs this fact, because the fact locks every collection.
    private const string LockedCollectionVariable = "METATRON_TEST_LOCKED_COLLECTION";

    // How long secret-tool may run before the fact stops waiting for it.
    private const int ToolTimeoutMs = 10_000;

    // The libsecret schema of this run, so the fact never meets a real key or another run's items.
    private static readonly string TestNamespace = "metatron-test-" + Guid.NewGuid().ToString("N")[..12];
    private static readonly string TestSchema = $"org.metatron.test.{TestNamespace}";

    [SkippableFact]
    [SupportedOSPlatform("linux")] // skips elsewhere, so the libsecret calls are reached only on Linux
    public void With_every_collection_locked_a_revoke_a_lookup_and_a_first_mint_of_a_name_with_no_item_each_refuse()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "libsecret is the Linux keystore.");
        Skip.IfNot(
            Environment.GetEnvironmentVariable(LockedCollectionVariable) == "1",
            $"{LockedCollectionVariable} is not 1: this fact locks every collection of the session's Secret Service, so it runs only in a session of its own.");
        var (locked, reason) = OsKeystoreAvailabilityProbe.ProbeKeystore(TestNamespace);
        Skip.If(locked, reason);

        using var mintLocks = new TempDirectory("metatron-mintlock-");
        using var provider = new LibsecretKeyProvider(TestSchema, new MintLockLocation(mintLocks.Path, LegacyDirectory: null));
        var absent = "never-stored-" + Guid.NewGuid().ToString("N");
        var revoke = () => provider.RevokeKey(absent);

        revoke.Should().NotThrow("with every collection unlocked, a search that finds no item proves the key gone");

        LockEveryCollection();

        // The same provider that returned before the lock asks again, so a refusal here shows that it sees a lock taken
        // between two of its calls.
        revoke.Should().Throw<CryptographicException>("a locked collection may hide an item under the name from the search")
            .Which.Message.Should().Contain(LibsecretKeyProvider.CannotProveGone).And.ContainEquivalentOf("failing closed");

        var lookup = () => provider.TryGetKey(absent, KeyMaterial.DefaultKeyBytes, out _);
        lookup.Should().Throw<CryptographicException>("a locked collection may hide an item under the name from the search")
            .Which.Message.Should().Contain(LibsecretKeyProvider.CannotProveAbsent);

        var mint = () => provider.GetOrCreateKey("first-mint-" + Guid.NewGuid().ToString("N"));
        mint.Should().Throw<CryptographicException>("a locked collection may hide a key already stored under the name")
            .Which.Message.Should().Contain(LibsecretKeyProvider.CannotProveAbsent);
    }

    // Locks every collection of the session's Secret Service: with no collection named, secret-tool locks them all.
    private static void LockEveryCollection()
    {
        var info = new ProcessStartInfo("secret-tool") { UseShellExecute = false };
        info.ArgumentList.Add("lock");

        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start secret-tool.");
        if (!process.WaitForExit(ToolTimeoutMs))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"secret-tool lock did not exit within {ToolTimeoutMs} ms.");
        }

        process.ExitCode.Should().Be(0, "secret-tool locked the session's collections");
    }
}
