using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Metatron.Sqlite;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// A key file that is a symbolic link. A lookup through a link whose target cannot be reached is refused naming the link,
/// on both file providers and on the existing-only password lookup above them, and is never answered as an absent key.
/// A DPAPI revoke of a key file that is a link is refused, the link stays and its blob still holds the key, and over a
/// chain of links the refusal names the file at the chain's end. A link to a present key file still reads through to its
/// key. On macOS, a key file that is a link whose recorded target this account may not read is refused as an entry that
/// could not be examined. A link fact skips where Windows refuses this account the privilege to create a link.
/// </summary>
[Trait("Platform", "Windows")] // has Windows-only facts: `scripts/test-full.cs --windows-only` runs this set on Windows
public sealed class KeyProviderHiddenKeyProofs
{
    private const string KeyName = "db";

    private const string CannotCreateSymbolicLink =
        "This account may not create a symbolic link: Windows grants it only to an administrator "
        + "(SeCreateSymbolicLinkPrivilege) or to a user in Developer Mode.";

    // HRESULT_FROM_WIN32(ERROR_PRIVILEGE_NOT_HELD, 1314): the HResult of the IOException .NET throws when Windows refuses
    // a symbolic link to an account without the privilege.
    private const int PrivilegeNotHeld = unchecked((int)0x80070522);

    // How long chmod may run before the fact stops waiting for it.
    private const int ToolTimeoutMs = 10_000;

    [SkippableFact]
    public void R02_A_key_file_that_links_to_a_missing_file_is_refused_naming_the_link_and_is_not_reported_absent()
    {
        using var dir = new TempDirectory("metatron-hiddenkey-", create: true);
        var link = Path.Combine(dir.Path, KeyName + ".key");
        var target = Path.Combine(dir.Path, "moved.key");
        CreateLinkOrSkip(link, target);

        var lookup = () => new UnprotectedFileKeyProvider(dir.Path).TryGetKey(KeyName, KeyMaterial.DefaultKeyBytes, out _);

        lookup.Should().Throw<CryptographicException>("the key may exist where the link points, so its absence is unproven")
            .Which.Message.Should().Contain(link).And.ContainEquivalentOf("failing closed");
        File.Exists(target).Should().BeFalse("a refused lookup creates nothing at the link's target");
    }

    [SkippableFact]
    public void R03_A_key_file_that_links_into_a_missing_folder_is_refused_naming_the_link_not_a_folder_that_exists_now()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "This fact covers the Windows folder-not-found road; Unix reports a missing target as a missing file.");

        using var dir = new TempDirectory("metatron-hiddenkey-", create: true);
        var link = Path.Combine(dir.Path, KeyName + ".key");
        var target = Path.Combine(dir.Path, "unmounted", KeyName + ".key");
        CreateLinkOrSkip(link, target);

        var lookup = () => new UnprotectedFileKeyProvider(dir.Path).TryGetKey(KeyName, KeyMaterial.DefaultKeyBytes, out _);

        // The key folder holds the link, so it exists; the folder that is missing is the target's, behind the link.
        lookup.Should().Throw<CryptographicException>("the key may exist where the link points, so its absence is unproven")
            .Which.Message.Should().Contain(link).And.NotContain("exists now");
    }

    [SkippableFact]
    public void R04_An_existing_only_password_lookup_over_a_key_file_link_to_a_missing_file_is_not_a_missing_key()
    {
        using var dir = new TempDirectory("metatron-hiddenkey-", create: true);
        var keyDirectory = Path.Combine(dir.Path, "keys");
        Directory.CreateDirectory(keyDirectory);
        CreateLinkOrSkip(Path.Combine(keyDirectory, KeyName + ".key"), Path.Combine(dir.Path, "moved.key"));

        var password = () => SqliteDatabaseKey.GetExistingPassword(
            new UnprotectedFileKeyProvider(keyDirectory), KeyName, Path.Combine(dir.Path, "encrypted.db"));

        // A missing-key error advises provisioning a key, which would put a new key in the place of one that may exist.
        password.Should().Throw<CryptographicException>("the key file cannot be read, so the keystore could not be asked")
            .Which.Should().NotBeOfType<StoreKeyMissingException>("a key behind a link whose target cannot be reached is not proven missing");
    }

    [SkippableFact]
    [SupportedOSPlatform("windows")] // skips elsewhere, so the DPAPI calls are reached only on Windows
    public void R05_A_dpapi_lookup_through_a_key_file_link_to_a_missing_file_is_refused_naming_the_link()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "DPAPI is Windows-only.");

        using var dir = new TempDirectory("metatron-hiddenkey-", create: true);
        var link = Path.Combine(dir.Path, KeyName + ".key");
        CreateLinkOrSkip(link, Path.Combine(dir.Path, "moved.key"));

        var lookup = () => new DpapiKeyProvider(dir.Path).TryGetKey(KeyName, KeyMaterial.DefaultKeyBytes, out _);

        lookup.Should().Throw<CryptographicException>("the key may exist where the link points, so its absence is unproven")
            .Which.Message.Should().Contain(link);
    }

    [SkippableFact]
    [SupportedOSPlatform("windows")] // skips elsewhere, so the DPAPI calls are reached only on Windows
    public void R06_A_dpapi_revoke_of_a_key_file_that_links_to_a_present_blob_is_refused_and_leaves_the_link_and_the_blob()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "DPAPI is Windows-only.");

        using var dir = new TempDirectory("metatron-hiddenkey-", create: true);
        var blobDirectory = Path.Combine(dir.Path, "blobs");
        var keyDirectory = Path.Combine(dir.Path, "keys");
        var minted = new DpapiKeyProvider(blobDirectory).GetOrCreateKey(KeyName);
        Directory.CreateDirectory(keyDirectory);
        var blob = Path.Combine(blobDirectory, KeyName + ".key");
        var link = Path.Combine(keyDirectory, KeyName + ".key");
        CreateLinkOrSkip(link, blob);
        var recordedTarget = new FileInfo(link).LinkTarget!;

        var revoke = () => new DpapiKeyProvider(keyDirectory).RevokeKey(KeyName);

        // Deleting the link would report the key destroyed while the blob it points at still unprotects to it.
        revoke.Should().Throw<CryptographicException>("a revoke that deletes only the link leaves the key recoverable")
            .Which.Message.Should().Contain(link).And.Contain(recordedTarget);
        new FileInfo(link).LinkTarget.Should().Be(recordedTarget, "the refused revoke leaves the link in place");
        new DpapiKeyProvider(blobDirectory).TryGetKey(KeyName, KeyMaterial.DefaultKeyBytes, out var kept)
            .Should().BeTrue("the refused revoke leaves the blob in place");
        // Compared as a flag, so a failure prints no key bytes.
        kept.AsSpan().SequenceEqual(minted).Should().BeTrue("the blob still unprotects to the key it held before the revoke");
    }

    [SkippableFact]
    [SupportedOSPlatform("windows")] // skips elsewhere, so the DPAPI calls are reached only on Windows
    public void R07_A_dpapi_revoke_of_a_key_file_that_links_to_nothing_is_refused_and_leaves_the_link()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "DPAPI is Windows-only.");

        using var dir = new TempDirectory("metatron-hiddenkey-", create: true);
        var link = Path.Combine(dir.Path, KeyName + ".key");
        CreateLinkOrSkip(link, Path.Combine(dir.Path, "unmounted", KeyName + ".key"));
        var recordedTarget = new FileInfo(link).LinkTarget!;

        var revoke = () => new DpapiKeyProvider(dir.Path).RevokeKey(KeyName);

        // A target that cannot be reached now may hold the key once its volume is back.
        revoke.Should().Throw<CryptographicException>("the key may exist where the link points, so its erasure is unproven")
            .Which.Message.Should().Contain(link).And.Contain(recordedTarget);
        new FileInfo(link).LinkTarget.Should().Be(recordedTarget, "the refused revoke leaves the link in place");
    }

    [SkippableFact]
    [SupportedOSPlatform("windows")] // skips elsewhere, so the DPAPI calls are reached only on Windows
    public void R09_A_dpapi_revoke_of_a_key_file_at_the_head_of_a_two_link_chain_names_the_blob_at_its_end()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "DPAPI is Windows-only.");

        using var dir = new TempDirectory("metatron-hiddenkey-", create: true);
        var blobDirectory = Path.Combine(dir.Path, "blobs");
        var keyDirectory = Path.Combine(dir.Path, "keys");
        new DpapiKeyProvider(blobDirectory).GetOrCreateKey(KeyName);
        Directory.CreateDirectory(keyDirectory);
        var blob = Path.Combine(blobDirectory, KeyName + ".key");
        var middle = Path.Combine(dir.Path, "middle.key");
        CreateLinkOrSkip(middle, blob);
        CreateLinkOrSkip(Path.Combine(keyDirectory, KeyName + ".key"), middle);

        var revoke = () => new DpapiKeyProvider(keyDirectory).RevokeKey(KeyName);

        // The middle link is not the key: deleting it and the head link would leave the blob, which still unprotects.
        revoke.Should().Throw<CryptographicException>("a revoke that deletes only the head link leaves the key recoverable")
            .Which.Message.Should().Contain(blob);
    }

    [SkippableFact]
    public void B01_A_key_file_that_links_to_a_present_key_file_reads_through_to_its_key()
    {
        using var dir = new TempDirectory("metatron-hiddenkey-", create: true);
        var realDirectory = Path.Combine(dir.Path, "real");
        var keyDirectory = Path.Combine(dir.Path, "keys");
        var minted = new UnprotectedFileKeyProvider(realDirectory).GetOrCreateKey(KeyName);
        Directory.CreateDirectory(keyDirectory);
        CreateLinkOrSkip(Path.Combine(keyDirectory, KeyName + ".key"), Path.Combine(realDirectory, KeyName + ".key"));

        var found = new UnprotectedFileKeyProvider(keyDirectory).TryGetKey(KeyName, KeyMaterial.DefaultKeyBytes, out var key);

        found.Should().BeTrue("the link's target is a present key file");
        // Compared as a flag, so a failure prints no key bytes.
        key.AsSpan().SequenceEqual(minted).Should().BeTrue("the lookup reads the key the target holds");
    }

    [SkippableFact]
    [SupportedOSPlatform("macos")] // skips elsewhere, so `chmod -h` runs only where it changes a link's own mode
    public void R08_On_macos_a_key_file_link_whose_target_this_account_may_not_read_is_refused_as_unexaminable()
    {
        Skip.IfNot(OperatingSystem.IsMacOS(), "Only macOS checks a symbolic link's own mode when its target is read; Linux ignores that mode.");
        Skip.If(Environment.IsPrivilegedProcess, "This process reads a link whatever its mode (it runs as root).");

        using var dir = new TempDirectory("metatron-hiddenkey-", create: true);
        var link = Path.Combine(dir.Path, KeyName + ".key");
        CreateLinkOrSkip(link, Path.Combine(dir.Path, "moved.key"));
        TakeEveryPermissionFromTheLinkItself(link);

        var lookup = () => new UnprotectedFileKeyProvider(dir.Path).TryGetKey(KeyName, KeyMaterial.DefaultKeyBytes, out _);

        // The open follows the link to its missing target and reports a missing file; the entry's flags say it is a link,
        // but its recorded target cannot be read, so whether it leads to the key is unknown.
        lookup.Should().Throw<CryptographicException>("a link whose target cannot be read is not proven to be no link")
            .Which.Message.Should().Contain(link).And.Contain("could not be examined").And.ContainEquivalentOf("failing closed");
    }

    // Creates `link` as a symbolic link to `target`, or skips the fact when Windows refuses this account the privilege.
    private static void CreateLinkOrSkip(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (IOException ex) when (OperatingSystem.IsWindows() && ex.HResult == PrivilegeNotHeld)
        {
            throw new SkipException(CannotCreateSymbolicLink);
        }
    }

    // Sets the mode of the link itself, not of its target, to no permission for anyone: `chmod -h` acts on the link.
    [SupportedOSPlatform("macos")]
    private static void TakeEveryPermissionFromTheLinkItself(string link)
    {
        var info = new ProcessStartInfo("chmod") { UseShellExecute = false };
        foreach (var argument in new[] { "-h", "000", link })
            info.ArgumentList.Add(argument);

        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start chmod.");
        if (!process.WaitForExit(ToolTimeoutMs))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"chmod -h did not exit within {ToolTimeoutMs} ms.");
        }

        process.ExitCode.Should().Be(0, "chmod -h changed the link's own mode");
    }
}
