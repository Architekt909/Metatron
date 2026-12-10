using System.Runtime.Versioning;
using System.Security.Cryptography;
using Metatron.Sqlite;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Key handling (Metatron ADR-0001 / ADR-0006): DPAPI key provider mints + persists a key once and
/// returns the same key thereafter, with the raw key never written in the clear. Windows-only by v1 milestone.
/// </summary>
[Trait("Platform", "Windows")] // has a Windows-only branch: `scripts/test-full.cs --windows-only` runs this set on Windows
public sealed class DpapiKeyProviderTests
{
    [Fact]
    public void GetOrCreateKey_creates_then_returns_the_same_protected_key()
    {
        // DPAPI is Windows-only in v1; the guard also satisfies CA1416 for the calls below.
        if (!OperatingSystem.IsWindows())
            return;

        using var dir = new TempDirectory("metatron-keytest-");
        var provider = new DpapiKeyProvider(dir.Path);

        var first = provider.GetOrCreateKey("db");
        var second = provider.GetOrCreateKey("db");

        first.Should().HaveCount(32);
        second.Should().Equal(first);

        // The on-disk blob is the key protected by DPAPI for this user: the raw key bytes appear nowhere in it (not
        // even behind a header), and DPAPI unprotects it back to exactly the key.
        var stored = File.ReadAllBytes(Path.Combine(dir.Path, "db.key"));
        stored.AsSpan().IndexOf(first).Should().Be(-1, "the raw key must never be written to disk, whole or embedded");
        ProtectedData.Unprotect(stored, optionalEntropy: null, DataProtectionScope.CurrentUser).Should().Equal(first);
    }

    [Fact]
    public void RevokeKey_deletes_the_protected_file_and_is_idempotent()
    {
        // ADR-0061: DPAPI is revocable — RevokeKey destroys the protected key FILE. Revoking a key that was
        // never created (or is already gone) is idempotent (the post-condition "no longer exists" already holds).
        if (!OperatingSystem.IsWindows())
            return;

        using var dir = new TempDirectory("metatron-keytest-");
        var provider = new DpapiKeyProvider(dir.Path);
        provider.CanRevoke.Should().BeTrue();

        // Idempotent on a never-created key (the directory may not even exist yet): a direct call must not
        // throw. Direct (not lambda) so the method's OperatingSystem.IsWindows() guard keeps CA1416 happy.
        provider.RevokeKey("db");

        var first = provider.GetOrCreateKey("db");
        File.Exists(Path.Combine(dir.Path, "db.key")).Should().BeTrue();

        provider.RevokeKey("db");
        File.Exists(Path.Combine(dir.Path, "db.key")).Should().BeFalse("RevokeKey must delete the protected key file");

        // Idempotent again (already gone), and a fresh GetOrCreateKey now mints a NEW, unrelated key.
        provider.RevokeKey("db");
        provider.GetOrCreateKey("db").Should().NotEqual(first, "the old key is destroyed; a new one is minted");
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")] // the assertion runs in a lambda, beyond the guard's flow analysis
    public void A_damaged_key_blob_is_refused_with_a_message_naming_the_file_and_both_causes()
    {
        // DPAPI is Windows-only; the guard also satisfies CA1416 for the calls below.
        if (!OperatingSystem.IsWindows())
            return;

        using var dir = new TempDirectory("metatron-keytest-");
        new DpapiKeyProvider(dir.Path).GetOrCreateKey("db");
        var keyFile = Path.Combine(dir.Path, "db.key");
        var stored = File.ReadAllBytes(keyFile);
        File.WriteAllBytes(keyFile, stored[..(stored.Length / 2)]);

        var reopen = () => new DpapiKeyProvider(dir.Path).GetOrCreateKey("db");

        // DPAPI's own error cannot tell a damaged blob from one protected by another user or machine, and naming only
        // one cause sends the reader to the wrong fix, so the message names the file and both causes.
        reopen.Should().Throw<CryptographicException>()
            .WithMessage($"*{keyFile}*damaged*different Windows user or machine*");
    }

    [Fact]
    [SupportedOSPlatform("windows")] // the assertion runs in a lambda, beyond the guard's flow analysis
    public void A_blob_that_unprotects_to_a_key_of_the_wrong_length_is_refused()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // A well-formed DPAPI blob of this user whose key is 16 bytes, where the caller asks for 32: DPAPI accepts it,
        // so only the provider's own length check stands between the caller and a key at half strength.
        using var dir = new TempDirectory("metatron-keytest-", create: true);
        var keyFile = Path.Combine(dir.Path, "db.key");
        File.WriteAllBytes(keyFile, ProtectedData.Protect(new byte[16], optionalEntropy: null, DataProtectionScope.CurrentUser));

        var read = () => new DpapiKeyProvider(dir.Path).GetOrCreateKey("db");

        read.Should().Throw<CryptographicException>().WithMessage($"*{keyFile}*");
    }

    [Fact]
    [SupportedOSPlatform("windows")] // the assertion runs in a lambda, beyond the guard's flow analysis
    public void A_revoke_that_cannot_delete_the_key_file_fails_closed_with_a_typed_error()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // Another handle holds the key file open with no sharing, so the delete fails. The revoke must not report
        // success for a key that still exists; it surfaces a typed error that names the key.
        using var dir = new TempDirectory("metatron-keytest-");
        var provider = new DpapiKeyProvider(dir.Path);
        provider.GetOrCreateKey("db");
        var keyFile = Path.Combine(dir.Path, "db.key");

        using (new FileStream(keyFile, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var revoke = () => provider.RevokeKey("db");

            revoke.Should().Throw<CryptographicException>().WithMessage("*'db'*may still be recoverable*")
                .WithInnerException<IOException>();
        }

        File.Exists(keyFile).Should().BeTrue("the key the revoke reported as not deleted is still there");
    }

    [Fact]
    public void A_scope_kek_name_is_stored_under_its_hashed_file_name_and_revoke_deletes_that_file()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // A per-scope key name holds a ':', illegal in a Windows file name, so the provider stores it under
        // "mtkek-" and the SHA-256 of the name. Revoking the same name must find and delete that same file.
        using var dir = new TempDirectory("metatron-keytest-");
        var provider = new DpapiKeyProvider(dir.Path);

        var key = provider.GetOrCreateKey("metatron-scope-kek:pii");

        provider.GetOrCreateKey("metatron-scope-kek:pii").Should().Equal(key, "the name maps to one file, so the key is stable");
        Directory.GetFiles(dir.Path).Select(Path.GetFileName).Should().ContainSingle()
            .Which.Should().MatchRegex(@"^mtkek-[0-9a-f]{64}\.key$");

        provider.RevokeKey("metatron-scope-kek:pii");

        Directory.GetFiles(dir.Path).Should().BeEmpty("revoke deletes the hashed file the name maps to");
    }
}
