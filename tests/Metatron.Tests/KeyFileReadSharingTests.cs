using System.Runtime.Versioning;
using System.Security.Cryptography;
using FluentAssertions.Execution;
using Metatron.Sqlite;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// A key file read beside another handle: a handle that holds read and delete access leaves the key readable through
/// both file providers, a handle that holds write access refuses it, and a key file of the wrong length is refused.
/// </summary>
[Trait("Platform", "Windows")] // the share checks are Windows share modes; those facts skip elsewhere
public sealed class KeyFileReadSharingTests
{
    private const string KeyName = "k";

    [SkippableFact]
    public void An_unprotected_key_file_held_with_delete_access_is_still_read_by_both_reads()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "A Windows share mode refuses this open; POSIX has no share check on it.");

        using var dir = new TempDirectory("metatron-keyshare-");
        var minted = new UnprotectedFileKeyProvider(dir.Path).GetOrCreateKey(KeyName);
        var reader = new UnprotectedFileKeyProvider(dir.Path);

        using (HoldWithDeleteAccess(KeyPath(dir.Path)))
        {
            ReadBothWays(reader, minted);
        }
    }

    [SkippableFact]
    [SupportedOSPlatform("windows")] // DPAPI runs only on Windows, and the fact skips elsewhere
    public void A_dpapi_key_file_held_with_delete_access_is_still_read_by_both_reads()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "DPAPI is Windows-only.");

        using var dir = new TempDirectory("metatron-keyshare-");
        var minted = new DpapiKeyProvider(dir.Path).GetOrCreateKey(KeyName);
        var reader = new DpapiKeyProvider(dir.Path);

        using (HoldWithDeleteAccess(KeyPath(dir.Path)))
        {
            ReadBothWays(reader, minted);
        }
    }

    [SkippableFact]
    [SupportedOSPlatform("windows")] // DPAPI runs only on Windows, and the fact skips elsewhere
    public void A_key_file_held_with_write_access_is_refused_by_both_reads_of_both_file_providers()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "A Windows share mode refuses this open; POSIX has no share check on it.");

        using var unprotectedDir = new TempDirectory("metatron-keyshare-");
        new UnprotectedFileKeyProvider(unprotectedDir.Path).GetOrCreateKey(KeyName);
        RefusedBesideAWriter(new UnprotectedFileKeyProvider(unprotectedDir.Path), KeyPath(unprotectedDir.Path));

        using var dpapiDir = new TempDirectory("metatron-keyshare-");
        new DpapiKeyProvider(dpapiDir.Path).GetOrCreateKey(KeyName);
        RefusedBesideAWriter(new DpapiKeyProvider(dpapiDir.Path), KeyPath(dpapiDir.Path));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(KeyMaterial.DefaultKeyBytes - 1)]
    [InlineData(KeyMaterial.DefaultKeyBytes + 1)]
    public void A_key_file_of_the_wrong_length_is_refused_by_both_reads_with_its_byte_count(int length)
    {
        using var dir = new TempDirectory("metatron-keyshare-", create: true);
        var path = KeyPath(dir.Path);
        var written = Enumerable.Repeat((byte)0x5A, length).ToArray();
        File.WriteAllBytes(path, written);
        var provider = new UnprotectedFileKeyProvider(dir.Path);
        var counts = $"*{path}*{written.Length} bytes but {KeyMaterial.DefaultKeyBytes} were expected*";

        var create = () => provider.GetOrCreateKey(KeyName);
        var lookup = () => provider.TryGetKey(KeyName, KeyMaterial.DefaultKeyBytes, out _);

        create.Should().Throw<CryptographicException>().WithMessage(counts, "GetOrCreateKey refuses a key of the wrong length");
        lookup.Should().Throw<CryptographicException>().WithMessage(counts, "TryGetKey refuses a key of the wrong length");
        File.ReadAllBytes(path).SequenceEqual(written).Should().BeTrue("a refused read leaves the key file as it was");
    }

    [SkippableFact]
    [SupportedOSPlatform("windows")] // DPAPI runs only on Windows, and the fact skips elsewhere
    public void A_revoke_deletes_a_dpapi_key_file_held_open_with_the_key_read_share_and_the_open_read_keeps_its_bytes()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "DPAPI is Windows-only.");

        using var dir = new TempDirectory("metatron-keyshare-");
        var provider = new DpapiKeyProvider(dir.Path);
        provider.GetOrCreateKey(KeyName);
        var path = KeyPath(dir.Path);
        var blob = File.ReadAllBytes(path);

        using var read = new FileStream(path, FileMode.Open, FileAccess.Read, KeyMaterial.KeyFileShare);
        var revoke = () => provider.RevokeKey(KeyName);

        revoke.Should().NotThrow("a revoke deletes a key file that a read with the key read share holds open");
        File.Exists(path).Should().BeFalse("the revoke deleted the key file");
        var held = new byte[read.Length];
        read.ReadExactly(held);
        held.SequenceEqual(blob).Should().BeTrue("the open read still reads the whole blob it opened");
    }

    private static string KeyPath(string directory) => Path.Combine(directory, KeyName + ".key");

    // FileOptions.DeleteOnClose is CreateFileW's FILE_FLAG_DELETE_ON_CLOSE, which refuses another open of the file that
    // does not share delete. This handle reads and shares read.
    private static FileStream HoldWithDeleteAccess(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.DeleteOnClose);

    private static void ReadBothWays(IKeyLookup reader, byte[] minted)
    {
        byte[]? created = null;
        byte[]? looked = null;
        var found = false;
        var create = () => { created = reader.GetOrCreateKey(KeyName); };
        var lookup = () => { found = reader.TryGetKey(KeyName, KeyMaterial.DefaultKeyBytes, out looked); };

        using (new AssertionScope())
        {
            create.Should().NotThrow("GetOrCreateKey reads a key file that another handle holds with read and delete access");
            lookup.Should().NotThrow("TryGetKey reads a key file that another handle holds with read and delete access");
        }

        created!.SequenceEqual(minted).Should().BeTrue("GetOrCreateKey returns the key on disk");
        found.Should().BeTrue("TryGetKey finds the key on disk");
        looked!.SequenceEqual(minted).Should().BeTrue("TryGetKey returns the key on disk");
    }

    private static void RefusedBesideAWriter(IKeyLookup reader, string path)
    {
        var before = File.ReadAllBytes(path);
        using (new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            var create = () => reader.GetOrCreateKey(KeyName);
            var lookup = () => reader.TryGetKey(KeyName, KeyMaterial.DefaultKeyBytes, out _);

            if (reader is DpapiKeyProvider)
            {
                // DPAPI turns every failure of its mint into its own typed error, with the refused read inside.
                var refused = create.Should().Throw<CryptographicException>("GetOrCreateKey does not read a key file another handle can write").Which;
                refused.Message.Should().Contain(path, "the error names the key file it could not read");
                refused.InnerException.Should().BeAssignableTo<IOException>("the writer's sharing violation is the cause");
            }
            else
            {
                create.Should().Throw<IOException>("GetOrCreateKey does not read a key file another handle can write");
            }

            lookup.Should().Throw<CryptographicException>()
                .WithMessage($"*{path}*", "TryGetKey does not read a key file another handle can write, and names it");
        }

        File.ReadAllBytes(path).SequenceEqual(before).Should().BeTrue("a refused read leaves the key file as it was");
    }
}
