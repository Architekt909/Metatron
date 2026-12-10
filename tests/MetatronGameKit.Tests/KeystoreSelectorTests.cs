using MetatronGameKit.Composition;

namespace MetatronGameKit.Tests;

/*
  KeystoreSelector chooses where a campaign's keys live and reports whether that choice can REVOKE keys (which
  the game needs to decide whether the "true forgetting" ending is available). The unprotected fallback is
  always testable; the OS-keystore path is only exercised where it exists (Windows here, via DPAPI in a temp
  directory), mirroring the repo's OS-gated key-provider tests.
*/
[Trait("Platform", "Windows")] // has a Windows-only branch: `scripts/test-full.cs --windows-only` runs this set on Windows
public sealed class KeystoreSelectorTests
{
    [Fact]
    public void Unprotected_fallback_reports_non_revocable_and_warns_loudly()
    {
        using var temp = new TempDir();
        var banner = new StringWriter();

        var choice = KeystoreSelector.UnprotectedFallback(temp.PathTo("book.db.keys"), banner);

        choice.Revocable.Should().BeFalse();
        banner.ToString().Should().Contain("UNPROTECTED");
        // The provider still works — the game is playable, just without propagating revocation.
        choice.Provider.GetOrCreateKey("inkandecho-atrest").Should().HaveCount(32);
    }

    [Fact]
    public void Unprotected_fallback_names_why_the_os_keystore_was_not_used()
    {
        using var temp = new TempDir();
        var banner = new StringWriter();

        KeystoreSelector.UnprotectedFallback(temp.PathTo("book.db.keys"), banner, "the keychain is locked");

        banner.ToString().Should().Contain("The OS key store said: the keychain is locked");
    }

    [Fact]
    public void Select_on_windows_picks_a_revocable_os_keystore()
    {
        // DPAPI is the Windows path; on other OSes this path isn't available here, so skip (the fallback test
        // above still covers the non-revocable branch). Mirrors DpapiKeyProviderTests' OS gate.
        if (!OperatingSystem.IsWindows())
            return;

        using var temp = new TempDir();
        var db = temp.PathTo("book.db");

        var choice = KeystoreSelector.Select(db);

        choice.Revocable.Should().BeTrue();
        choice.Provider.GetOrCreateKey("inkandecho-atrest").Should().HaveCount(32);
    }
}
