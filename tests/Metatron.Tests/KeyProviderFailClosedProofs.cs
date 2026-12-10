using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Fail-closed key providers. On Linux and macOS, a file provider that cannot open its key folder refuses to create a
/// key and writes nothing, and a create whose directory fsync fails hands back no key: it removes the entry it made, or,
/// when it cannot, keeps the file and says the key was not handed back. A no-clobber publish or create onto a name another
/// creator made first reports that name as already existing and keeps the first creator's bytes. On Linux, the first-mint
/// lock's directory comes from the user database's home directory whatever the environment says, a lock file that
/// cannot be opened fails the lock and the libsecret mint closed, and two locations that share a legacy directory exclude
/// each other through it. Key names fall into a bounded set of stripe files. A libsecret revoke in a locked keyring
/// throws and leaves the item. A DPAPI revoke on a volume that is not there, or of a key file the account may neither see
/// nor delete, throws. A DPAPI mint that its folder refuses throws <see cref="CryptographicException"/> with the refusal
/// inside. A folder-not-found does not prove a key absent when the key folder exists, and a folder whose parent sync fails
/// is removed again, so a retry creates it and syncs its parent. These boundaries hold as well: a key folder the owner may
/// read, write and search mints one key; a DPAPI revoke below a real folder that was never created returns, and a
/// folder-not-found under that folder proves the key absent; a libsecret revoke of a name with no item returns; and a
/// scope revoke the provider refused throws, and its retry returns.
/// </summary>
[Trait("Platform", "Windows")] // has Windows-only facts: `scripts/test-full.cs --windows-only` runs this set on Windows
[Collection("OsKeystore")] // one fact talks to the real Secret Service, which the keystore classes share
public sealed class KeyProviderFailClosedProofs
{
    private const string KeyName = "db";

    // The owner may read, write and search the folder.
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    // The owner may create entries in the folder and reach them by name, but may not list it, so the folder cannot be
    // opened for reading.
    private const UnixFileMode WriteAndSearchOnly = UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    // The owner may list the folder and reach its entries, but may not create or remove an entry in it.
    private const UnixFileMode ReadAndSearchOnly = UnixFileMode.UserRead | UnixFileMode.UserExecute;

    // EIO, the errno a failing device gives an fsync: 5 on Linux and Darwin alike.
    private const int Eio = 5;

    // Set to 1 only in the keystore job's session that runs the locked-keyring fact, because that fact locks the
    // session's keyring and leaves it locked.
    private const string LockedKeyringVariable = "METATRON_TEST_LOCKED_KEYRING";

    // How long a command-line tool the test starts may run before the test stops waiting for it.
    private const int ToolTimeoutMs = 10_000;

    // The libsecret schema of this run, so a keystore fact never meets a real key or another run's items.
    private static readonly string TestNamespace = "metatron-test-" + Guid.NewGuid().ToString("N")[..12];
    private static readonly string TestSchema = $"org.metatron.test.{TestNamespace}";

    private static readonly DateTimeOffset Origin = new(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);

    private static readonly byte[] WinnerBytes = [0x57, 0x49, 0x4e, 0x4e, 0x45, 0x52, 0x01, 0x02, 0x03];
    private static readonly byte[] LoserBytes = [0x4c, 0x4f, 0x53, 0x45, 0x52, 0xfe, 0xfd];
    private static readonly byte[] NewKeyBytes = [0x4e, 0x45, 0x57, 0x4b, 0x45, 0x59, 0x0a, 0x0b];

    [SkippableFact]
    [UnsupportedOSPlatform("windows")] // skips on Windows, so the Unix file-mode calls are never reached there
    public void R01_A_key_folder_this_user_may_write_but_not_read_refuses_the_mint_and_leaves_no_file()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix file modes do not exist on Windows.");

        using var dir = new TempDirectory("metatron-failclosed-", create: true);
        using (new FolderMode(dir.Path, WriteAndSearchOnly))
        {
            Skip.If(ThisProcessCanList(dir.Path), "This process lists a folder it has no read permission on (it runs as root).");

            var mint = () => new UnprotectedFileKeyProvider(dir.Path).GetOrCreateKey(KeyName);

            mint.Should().Throw<IOException>("the provider cannot open the key folder to make a new entry durable")
                .Which.Message.Should().Contain(dir.Path).And.Contain("errno").And.Contain("none was created");
        }

        Directory.GetFiles(dir.Path).Should().BeEmpty("a refused mint writes neither a key file nor a temp file");
    }

    [SkippableFact]
    [UnsupportedOSPlatform("windows")] // skips on Windows, so the Unix file-mode calls are never reached there
    public void R02_A_second_mint_into_that_folder_refuses_again_and_still_leaves_no_file()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix file modes do not exist on Windows.");

        using var dir = new TempDirectory("metatron-failclosed-", create: true);
        using (new FolderMode(dir.Path, WriteAndSearchOnly))
        {
            Skip.If(ThisProcessCanList(dir.Path), "This process lists a folder it has no read permission on (it runs as root).");

            var provider = new UnprotectedFileKeyProvider(dir.Path);
            var mint = () => provider.GetOrCreateKey(KeyName);

            mint.Should().Throw<IOException>("the first mint cannot open the key folder");
            mint.Should().Throw<IOException>("the retry finds no file from the first call, so it refuses the same way");
        }

        Directory.GetFiles(dir.Path).Should().BeEmpty("neither refused mint writes a key file or a temp file");
    }

    [Fact]
    public void R03_Publishing_onto_a_name_another_creator_published_first_does_not_throw_and_keeps_the_winners_bytes()
    {
        using var dir = new TempDirectory("metatron-failclosed-", create: true);
        var final = Path.Combine(dir.Path, KeyName + ".key");
        var temp = Path.Combine(dir.Path, "loser.tmp");
        File.WriteAllBytes(final, WinnerBytes);
        File.WriteAllBytes(temp, LoserBytes);

        var publish = () => DurableFileSystem.PublishNoClobber(temp, final);

        publish.Should().NotThrow("a name another creator published first is the race's normal end, not a failure")
            .Which.Should().Be(PublishOutcome.AlreadyExisted, "the publish reports that the name was already taken");
        File.ReadAllBytes(final).Should().Equal(WinnerBytes, "the publish never replaces the winner's file");
    }

    [SkippableFact]
    public void R04_Creating_a_file_another_creator_made_first_does_not_throw_keeps_the_winners_bytes_and_leaves_no_temp()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "This fact covers the Windows publish, which tells an existing name by its error code.");

        using var dir = new TempDirectory("metatron-failclosed-", create: true);
        var final = Path.Combine(dir.Path, KeyName + ".key");
        File.WriteAllBytes(final, WinnerBytes);

        var create = () => DurableFileSystem.CreateNoClobber(final, LoserBytes);

        create.Should().NotThrow("a name another creator made first is the race's normal end, not a failure")
            .Which.Should().Be(PublishOutcome.AlreadyExisted, "the create reports that the name was already taken");
        File.ReadAllBytes(final).Should().Equal(WinnerBytes, "the create never replaces the winner's file");
        Directory.GetFiles(dir.Path, "*.tmp").Should().BeEmpty("the create removes its own temp file");
    }

    [SkippableFact]
    [SupportedOSPlatform("windows")] // skips elsewhere, so the DPAPI calls are reached only on Windows
    public void R05_A_dpapi_revoke_on_a_drive_that_is_not_mapped_fails_closed_as_a_revoke()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "DPAPI is Windows-only.");

        var mapped = DriveInfo.GetDrives().Select(drive => char.ToUpperInvariant(drive.Name[0])).ToHashSet();
        var unmapped = Enumerable.Range(0, 'Z' - 'D' + 1).Select(offset => (char)('Z' - offset)).Where(letter => !mapped.Contains(letter)).ToList();
        Skip.If(unmapped.Count == 0, "Every drive letter from D to Z is mapped on this machine.");

        // A volume can be mounted at the letter after the snapshot above, so every name below is this run's own: the revoke
        // can never delete a key file that some other owner keeps on that volume.
        var folder = $@"{unmapped[0]}:\metatron-failclosed-{Guid.NewGuid():N}";
        var keyName = "failclosed-" + Guid.NewGuid().ToString("N");
        var revoke = () => new DpapiKeyProvider(folder).RevokeKey(keyName);

        revoke.Should().Throw<CryptographicException>("a key on a volume that is not there may still exist")
            .Which.Message.Should().StartWith("Could not revoke").And.Contain($"'{keyName}'")
            .And.Contain("may still be recoverable").And.NotContain("Could not read");
    }

    [SkippableFact]
    [SupportedOSPlatform("windows")] // skips elsewhere, so the DPAPI and access-control calls are reached only on Windows
    public void R06_A_dpapi_revoke_of_a_key_file_this_user_may_not_see_fails_closed()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "DPAPI is Windows-only.");

        using var dir = new TempDirectory("metatron-failclosed-", create: true);
        var provider = new DpapiKeyProvider(dir.Path);
        provider.GetOrCreateKey(KeyName);
        var keyFile = Path.Combine(dir.Path, KeyName + ".key");

        using (AccessDenial.OnFile(keyFile, FileSystemRights.ReadAttributes | FileSystemRights.Delete))
        using (AccessDenial.OnFolder(dir.Path, FileSystemRights.ListDirectory | FileSystemRights.DeleteSubdirectoriesAndFiles))
        {
            Skip.If(File.Exists(keyFile), "This account still sees the key file under the denials, so the file is not hidden from it.");

            var revoke = () => provider.RevokeKey(KeyName);

            revoke.Should().Throw<CryptographicException>("a key file the account may not see or delete may still exist")
                .Which.Message.Should().Contain($"'{KeyName}'").And.Contain("may still be recoverable");
        }

        File.Exists(keyFile).Should().BeTrue("the key the revoke reported as not deleted is still there");
    }

    [SkippableFact]
    [SupportedOSPlatform("windows")] // skips elsewhere, so the DPAPI and access-control calls are reached only on Windows
    public void R07_A_dpapi_mint_into_a_folder_that_refuses_new_files_fails_closed_naming_the_key_file()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "DPAPI is Windows-only.");

        using var dir = new TempDirectory("metatron-failclosed-", create: true);
        var keyFile = Path.Combine(dir.Path, KeyName + ".key");

        using (AccessDenial.OnFolder(dir.Path, FileSystemRights.CreateFiles))
        {
            var mint = () => new DpapiKeyProvider(dir.Path).GetOrCreateKey(KeyName);

            var refused = mint.Should().Throw<CryptographicException>("an OS keystore provider reports a refused mint as its own typed error").Which;
            refused.Message.Should().Contain(keyFile).And.Contain("No key was handed back");
            refused.InnerException.Should().BeAssignableTo<UnauthorizedAccessException>("the folder's refusal is the cause");
        }
    }

    [SkippableFact]
    [SupportedOSPlatform("windows")] // skips elsewhere, so the DPAPI calls are reached only on Windows
    public void R08_A_dpapi_revoke_in_a_key_folder_that_was_never_created_returns()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "DPAPI is Windows-only.");

        using var dir = new TempDirectory("metatron-failclosed-");
        var revoke = () => new DpapiKeyProvider(dir.Path).RevokeKey(KeyName);

        revoke.Should().NotThrow("the key folder below the real temp folder was never created, so no key exists");
    }

    [SkippableFact]
    [UnsupportedOSPlatform("windows")] // skips on Windows, so the Unix file-mode calls are never reached there
    public void R09_A_key_folder_this_user_may_read_write_and_search_mints_one_key_and_hands_it_back_twice()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix file modes do not exist on Windows.");

        using var dir = new TempDirectory("metatron-failclosed-", create: true);
        File.SetUnixFileMode(dir.Path, OwnerOnly);
        var provider = new UnprotectedFileKeyProvider(dir.Path);

        var first = provider.GetOrCreateKey(KeyName);
        var second = provider.GetOrCreateKey(KeyName);

        first.Should().HaveCount(KeyMaterial.DefaultKeyBytes);
        second.Should().Equal(first, "the second call reads the key the first call created");
        Directory.GetFiles(dir.Path).Should().ContainSingle("one key file and no temp file remain")
            .Which.Should().Be(Path.Combine(dir.Path, KeyName + ".key"));
    }

    [SkippableFact]
    [SupportedOSPlatform("linux")] // skips elsewhere, so the libsecret calls are reached only on Linux
    public void R10_A_libsecret_revoke_of_a_name_that_holds_no_item_returns()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "libsecret is the Linux keystore.");
        var (locked, reason) = OsKeystoreAvailabilityProbe.ProbeKeystore(TestNamespace);
        Skip.If(locked, reason);

        using var provider = new LibsecretKeyProvider(TestSchema);
        var revoke = () => provider.RevokeKey("never-stored-" + Guid.NewGuid().ToString("N"));

        revoke.Should().NotThrow("a name with no item holds no key to destroy");
    }

    [Fact]
    public void R11_A_scope_revoke_the_provider_refused_throws_and_its_retry_returns_with_the_scope_shredded()
    {
        using var path = new TempDbPath();
        var vault = new VaultThatRefusesTheFirstDestroy();
        using var store = new SqliteEventStore(
            new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true }),
            new ManualClock(Origin), new MonotonicIdGenerator(), payloadKeyProvider: vault.Provider());
        store.Append(new EventData { StreamId = "pii", Kind = "secret.note", Payload = """{"ssn":"123-45-6789"}""", SchemaVersion = 1 });

        var revoke = () => store.Maintenance.RevokeScopeKey("pii");

        revoke.Should().Throw<CryptographicException>("the caller learns that the external key was not destroyed");
        revoke.Should().NotThrow("the retry asks the provider again, and the provider destroys the key");
        vault.Destroyed.Should().ContainSingle("the retry destroyed the scope's external key");
        store.ReadFrom(0).Single().Payload.Should().Be(ShreddedPayload.Json);
    }

    [SkippableFact]
    public void R12_A_create_whose_directory_fsync_fails_removes_the_entry_it_made_and_hands_back_no_key()
    {
        Skip.If(OperatingSystem.IsWindows(), "A create fsyncs its directory on Linux and macOS only.");

        using var dir = new TempDirectory("metatron-failclosed-", create: true);
        var final = Path.Combine(dir.Path, KeyName + ".key");

        var create = () => DurableFileSystem.CreateNoClobber(final, NewKeyBytes, FailTheFsyncWithEio);

        create.Should().Throw<IOException>("an entry whose directory sync failed might not survive a power loss")
            .Which.Message.Should().Contain(final).And.Contain("no key was handed back");
        File.Exists(final).Should().BeFalse("the create removed the entry it published, so a retry finds no file");
        Directory.GetFiles(dir.Path, "*.tmp").Should().BeEmpty("the create removes its own temp file");
    }

    [SkippableFact]
    [UnsupportedOSPlatform("windows")] // skips on Windows, so the Unix file-mode calls are never reached there
    public void R13_A_create_that_can_neither_fsync_nor_remove_its_entry_keeps_the_file_and_says_no_key_was_handed_back()
    {
        Skip.If(OperatingSystem.IsWindows(), "A create fsyncs its directory on Linux and macOS only.");
        Skip.If(Environment.IsPrivilegedProcess, "This process may remove an entry from a folder it has no write permission on (it runs as root).");

        using var dir = new TempDirectory("metatron-failclosed-", create: true);
        var final = Path.Combine(dir.Path, KeyName + ".key");

        // The fsync fails after the folder stops accepting changes, so the create cannot remove the entry it published.
        var create = () => DurableFileSystem.CreateNoClobber(final, NewKeyBytes, fd =>
        {
            File.SetUnixFileMode(dir.Path, ReadAndSearchOnly);
            return FailTheFsyncWithEio(fd);
        });

        try
        {
            var refused = create.Should().Throw<IOException>("the entry might not survive a power loss and could not be removed").Which;
            refused.Message.Should().Contain(final).And.Contain("not handed back")
                .And.NotContainEquivalentOf("delete", "the message gives no order to delete a file that may hold a key in use");
            refused.InnerException.Should().NotBeNull("the failed removal is the cause");
        }
        finally
        {
            File.SetUnixFileMode(dir.Path, OwnerOnly);
        }

        File.ReadAllBytes(final).Should().Equal(NewKeyBytes, "the file the create could not remove is still there, whole");
    }

    [SkippableFact]
    [SupportedOSPlatform("linux")] // skips elsewhere, so the user-database and environment calls are reached only on Linux
    public void R14_The_mint_lock_directory_comes_from_the_user_database_whatever_the_environment_says()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "The first-mint lock exists only on Linux.");

        var expected = Path.Combine(PasswdHomeOf(Posix.GetUid()), MintLockLocation.CacheFolderName, MintLockLocation.LockFolderName);
        using var runtime = new TempDirectory("metatron-env-runtime-", create: true);
        using var cache = new TempDirectory("metatron-env-cache-", create: true);
        using var home = new TempDirectory("metatron-env-home-", create: true);
        string[] variables = ["XDG_RUNTIME_DIR", "XDG_CACHE_HOME", "HOME"];
        var originals = variables.ToDictionary(variable => variable, Environment.GetEnvironmentVariable, StringComparer.Ordinal);

        var primaries = new List<string>();
        try
        {
            NativeEnv.Set("XDG_RUNTIME_DIR", runtime.Path);
            NativeEnv.Set("XDG_CACHE_HOME", cache.Path);
            NativeEnv.Set("HOME", home.Path);
            primaries.Add(MintLockLocation.ForCurrentUser().PrimaryDirectory);

            NativeEnv.Restore("XDG_RUNTIME_DIR", original: null);
            NativeEnv.Restore("XDG_CACHE_HOME", original: null);
            primaries.Add(MintLockLocation.ForCurrentUser().PrimaryDirectory);

            NativeEnv.Restore("HOME", original: null);
            primaries.Add(MintLockLocation.ForCurrentUser().PrimaryDirectory);
        }
        finally
        {
            foreach (var (variable, original) in originals)
                NativeEnv.Restore(variable, original);
        }

        primaries.Should().Equal(Enumerable.Repeat(expected, variables.Length), "every process of this user computes the same lock directory");
        foreach (var folder in new[] { runtime.Path, cache.Path, home.Path })
            Directory.EnumerateFileSystemEntries(folder).Should().BeEmpty("computing the location creates nothing");
    }

    [Fact]
    public void R15_A_home_directory_that_is_missing_empty_or_relative_refuses_the_lock_location()
    {
        const uint uid = 1234;
        foreach (var refusedHome in new string?[] { null, "", "rel/dir" })
        {
            var locate = () => MintLockLocation.FromPasswdHome(uid, refusedHome);

            locate.Should().Throw<CryptographicException>($"the home directory '{refusedHome}' cannot hold the lock")
                .Which.Message.Should().Contain($"user id {uid}");
        }

        var absoluteHome = Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, "home", "u");

        MintLockLocation.FromPasswdHome(uid, absoluteHome).Should().Be(
            new MintLockLocation(Path.Combine(absoluteHome, MintLockLocation.CacheFolderName, MintLockLocation.LockFolderName), LegacyDirectory: null),
            "an absolute home directory holds the lock folder, and no legacy directory comes with it");
    }

    [SkippableFact]
    [SupportedOSPlatform("linux")] // skips elsewhere, so the lock and the Unix file-mode calls are reached only on Linux
    public void R16_A_lock_directory_where_no_lock_file_can_be_made_fails_the_lock_closed_naming_the_file()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "The first-mint lock exists only on Linux.");
        Skip.If(Environment.IsPrivilegedProcess, "This process may create a file in a folder it has no write permission on (it runs as root).");

        using var dir = new TempDirectory("metatron-mintlock-", create: true);
        var lockFile = Path.Combine(dir.Path, CrossProcessMintLock.StripeFileName(CrossProcessMintLock.KeyDigest(TestSchema, KeyName)));

        using (new FolderMode(dir.Path, ReadAndSearchOnly))
        {
            var acquire = () => CrossProcessMintLock.Acquire(new MintLockLocation(dir.Path, LegacyDirectory: null), TestSchema, KeyName);

            acquire.Should().Throw<CryptographicException>("without the lock two processes could mint different keys under one name")
                .Which.Message.Should().Contain(lockFile).And.Contain("errno");
        }
    }

    [SkippableFact]
    [SupportedOSPlatform("linux")] // skips elsewhere, so the lock is reached only on Linux
    public void R17_A_folder_in_the_place_of_the_lock_file_fails_the_lock_closed_naming_that_path()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "The first-mint lock exists only on Linux.");

        using var dir = new TempDirectory("metatron-mintlock-", create: true);
        var lockFile = Path.Combine(dir.Path, CrossProcessMintLock.StripeFileName(CrossProcessMintLock.KeyDigest(TestSchema, KeyName)));
        Directory.CreateDirectory(lockFile);

        var acquire = () => CrossProcessMintLock.Acquire(new MintLockLocation(dir.Path, LegacyDirectory: null), TestSchema, KeyName);

        acquire.Should().Throw<CryptographicException>("a folder cannot be opened as the lock file")
            .Which.Message.Should().Contain(lockFile);
    }

    [Fact]
    public void R18_Key_names_fall_into_a_bounded_set_of_stripe_files_named_by_the_leading_digest_bytes()
    {
        var lowest = new byte[SHA256.HashSizeInBytes];
        var highest = Enumerable.Repeat(byte.MaxValue, SHA256.HashSizeInBytes).ToArray();
        var hexDigits = 2 * CrossProcessMintLock.StripeIndexBytes;

        CrossProcessMintLock.StripeFileName(lowest).Should().Be("metatron-mintlock-" + new string('0', hexDigits) + ".lock");
        CrossProcessMintLock.StripeFileName(highest).Should().Be("metatron-mintlock-" + new string('f', hexDigits) + ".lock");

        var fileNames = Enumerable.Range(0, CrossProcessMintLock.StripeCount + 1)
            .Select(index => CrossProcessMintLock.StripeFileName(CrossProcessMintLock.KeyDigest(TestSchema, $"key-{index}")))
            .ToHashSet(StringComparer.Ordinal);

        fileNames.Count.Should().BeLessThanOrEqualTo(CrossProcessMintLock.StripeCount, "more key names than stripes still share the stripe files");
    }

    [SkippableFact]
    [SupportedOSPlatform("linux")] // skips elsewhere, so the lock is reached only on Linux
    public async Task R19_Two_lock_locations_that_share_a_legacy_directory_exclude_each_other_through_it()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "The first-mint lock exists only on Linux.");

        using var primaryA = new TempDirectory("metatron-mintlock-a-");
        using var primaryB = new TempDirectory("metatron-mintlock-b-");
        using var legacy = new TempDirectory("metatron-mintlock-legacy-");

        // A and B have different primary directories, as a process of the earlier rule and one of this rule do, so only
        // the shared legacy lock file can make B wait.
        var lockA = CrossProcessMintLock.Acquire(new MintLockLocation(primaryA.Path, legacy.Path), TestSchema, KeyName);
        Task b;
        try
        {
            b = Task.Factory.StartNew(
                () => CrossProcessMintLock.Acquire(new MintLockLocation(primaryB.Path, legacy.Path), TestSchema, KeyName).Dispose(),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            (await Task.WhenAny(b, Task.Delay(Waits.BlockedProbe))).Should().NotBeSameAs(b, "B waits while A holds the legacy lock");
        }
        finally
        {
            lockA.Dispose();
        }

        (await Task.WhenAny(b, Task.Delay(Waits.HangCeiling))).Should().BeSameAs(b, "B acquires once A has released");
        await b;
    }

    [SkippableFact]
    [SupportedOSPlatform("linux")] // skips elsewhere, so the libsecret and Unix file-mode calls are reached only on Linux
    public void R20_A_libsecret_first_mint_whose_lock_file_cannot_be_made_fails_closed_and_stores_no_item()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "libsecret is the Linux keystore.");
        Skip.If(Environment.IsPrivilegedProcess, "This process may create a file in a folder it has no write permission on (it runs as root).");
        var (locked, reason) = OsKeystoreAvailabilityProbe.ProbeKeystore(TestNamespace);
        Skip.If(locked, reason);

        using var dir = new TempDirectory("metatron-mintlock-", create: true);
        var name = "never-stored-" + Guid.NewGuid().ToString("N");
        var lockFile = Path.Combine(dir.Path, CrossProcessMintLock.StripeFileName(CrossProcessMintLock.KeyDigest(TestSchema, name)));
        using var provider = new LibsecretKeyProvider(TestSchema, new MintLockLocation(dir.Path, LegacyDirectory: null));

        using (new FolderMode(dir.Path, ReadAndSearchOnly))
        {
            var mint = () => provider.GetOrCreateKey(name);

            mint.Should().Throw<CryptographicException>("without the lock two processes could mint different keys under one name")
                .Which.Message.Should().Contain(lockFile).And.Contain("errno");
        }

        provider.TryGetKey(name, KeyMaterial.DefaultKeyBytes, out _).Should().BeFalse("the refused mint stored no item");
    }

    [SkippableFact]
    [SupportedOSPlatform("linux")] // skips elsewhere, so the libsecret calls are reached only on Linux
    public void R21_A_libsecret_revoke_in_a_locked_keyring_fails_closed_and_the_item_stays()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "libsecret is the Linux keystore.");
        Skip.IfNot(
            Environment.GetEnvironmentVariable(LockedKeyringVariable) == "1",
            $"{LockedKeyringVariable} is not 1: this fact locks the session's keyring, so it runs only in a session of its own.");
        var (locked, reason) = OsKeystoreAvailabilityProbe.ProbeKeystore(TestNamespace);
        Skip.If(locked, reason);

        using var dir = new TempDirectory("metatron-mintlock-");
        var name = "locked-" + Guid.NewGuid().ToString("N");
        using var provider = new LibsecretKeyProvider(TestSchema, new MintLockLocation(dir.Path, LegacyDirectory: null));
        provider.GetOrCreateKey(name);

        // With no collection named, secret-tool locks every collection of the session's Secret Service.
        _ = RunTool("secret-tool", "lock");

        var revoke = () => provider.RevokeKey(name);
        var lookup = () => provider.TryGetKey(name, KeyMaterial.DefaultKeyBytes, out _);

        revoke.Should().Throw<CryptographicException>("a clear leaves an item in a locked keyring, so the key may still be recoverable")
            .Which.Message.Should().Contain("still holds an item").And.Contain("locked").And.Contain("stored a key under the name since");
        lookup.Should().Throw<CryptographicException>("the item the revoke could not clear is still there")
            .Which.Message.Should().Contain("holds an item");
    }

    [Fact]
    public void R22_A_folder_not_found_under_a_key_folder_that_exists_does_not_prove_the_key_absent()
    {
        // A volume that was absent at the delete and is back when the walk runs: the key folder exists and holds the key.
        // A not-found the folder's existence contradicts says nothing about the key, so the walk must not call it absent.
        using var dir = new TempDirectory("metatron-failclosed-", create: true);
        var keyFile = Path.Combine(dir.Path, KeyName + ".key");
        File.WriteAllBytes(keyFile, NewKeyBytes);

        var doubt = KeyMaterial.ProveFolderMissing(keyFile);

        doubt.Should().NotBeNull("the key folder exists, so the folder-not-found is contradicted and the key may still be there");
    }

    [Fact]
    public void R23_A_folder_not_found_under_a_key_folder_that_was_never_created_proves_the_key_absent()
    {
        using var parent = new TempDirectory("metatron-failclosed-", create: true);
        var keyFile = Path.Combine(parent.Path, "keys", KeyName + ".key");

        var doubt = KeyMaterial.ProveFolderMissing(keyFile);

        doubt.Should().BeNull("the key folder is missing and its parent is a directory, so the key folder was never created");
    }

    [Fact]
    public void R24_A_folder_whose_parent_sync_fails_is_removed_again_so_a_retry_creates_and_syncs_it()
    {
        // A failed parent sync must not leave the new folders behind: a retry would find them, sync nothing, and hand back
        // a key whose folder entry might not survive a power loss.
        using var dir = new TempDirectory("metatron-failclosed-", create: true);
        var top = Path.Combine(dir.Path, "a");
        var keys = Path.Combine(top, "keys");
        var synced = new List<string>();

        var failedCreate = () => DurableFileSystem.CreateDirectoryDurably(keys, FailTheFolderSync);

        failedCreate.Should().Throw<IOException>("a folder whose entry could not be synced might not survive a power loss");
        Directory.Exists(top).Should().BeFalse("the call removes every folder it created when a parent sync fails");

        DurableFileSystem.CreateDirectoryDurably(keys, synced.Add);

        Directory.Exists(keys).Should().BeTrue("the retry creates the whole chain again");
        synced.Should().Equal([Path.GetFullPath(dir.Path), Path.GetFullPath(top)],
            "the retry finds the folders missing again, so it syncs the parent of each one, top first");
    }

    // The directory fsync seam's failure: EIO, set as the last P/Invoke error, as a failed fsync sets it.
    private static int FailTheFsyncWithEio(int directoryFd)
    {
        Marshal.SetLastPInvokeError(Eio);
        return -1;
    }

    // The folder sync seam's failure: the IOException a parent directory's fsync raises when it fails.
    private static void FailTheFolderSync(string parentDirectory) =>
        throw new IOException($"Test sync failure: could not fsync '{parentDirectory}'.");

    // The home directory the user database records for uid: the sixth field of `getent passwd <uid>`.
    private static string PasswdHomeOf(uint uid) =>
        RunTool("getent", "passwd", uid.ToString(System.Globalization.CultureInfo.InvariantCulture)).Trim().Split(':')[5];

    // Runs a command-line tool, and returns what it printed when it exits 0 within the timeout.
    private static string RunTool(string fileName, params string[] arguments)
    {
        var info = new ProcessStartInfo(fileName) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);

        // The tools this class runs print at most one short line, which fits in the pipe, so the tool can exit before its
        // output is read.
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {fileName}.");
        if (!process.WaitForExit(ToolTimeoutMs))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{fileName} {string.Join(' ', arguments)} did not exit within {ToolTimeoutMs} ms.");
        }

        return process.ExitCode == 0
            ? process.StandardOutput.ReadToEnd()
            : throw new InvalidOperationException($"{fileName} {string.Join(' ', arguments)} exited with {process.ExitCode}.");
    }

    [UnsupportedOSPlatform("windows")]
    private static bool ThisProcessCanList(string directory)
    {
        try
        {
            _ = Directory.GetFileSystemEntries(directory);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Sets a folder's Unix mode until disposed, then gives the owner read, write and search again.
    [UnsupportedOSPlatform("windows")]
    private sealed class FolderMode : IDisposable
    {
        private readonly string _directory;

        public FolderMode(string directory, UnixFileMode mode)
        {
            _directory = directory;
            File.SetUnixFileMode(directory, mode);
        }

        public void Dispose() => File.SetUnixFileMode(_directory, OwnerOnly);
    }

    // Adds an access-control entry that denies this account the given rights on one file or folder, and on nothing it
    // holds, until disposed. The owner keeps the right to change the access control, so the entry can be removed.
    [SupportedOSPlatform("windows")]
    private sealed class AccessDenial : IDisposable
    {
        private readonly Func<FileSystemSecurity> _read;
        private readonly Action<FileSystemSecurity> _write;
        private readonly FileSystemAccessRule _rule;

        private AccessDenial(Func<FileSystemSecurity> read, Action<FileSystemSecurity> write, FileSystemRights rights)
        {
            _read = read;
            _write = write;
            _rule = new FileSystemAccessRule(
                WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("The current Windows account has no security identifier."),
                rights,
                InheritanceFlags.None,
                PropagationFlags.None,
                AccessControlType.Deny);
            var security = _read();
            security.AddAccessRule(_rule);
            _write(security);
        }

        public static AccessDenial OnFile(string path, FileSystemRights rights)
        {
            var file = new FileInfo(path);
            return new AccessDenial(() => file.GetAccessControl(), security => file.SetAccessControl((FileSecurity)security), rights);
        }

        public static AccessDenial OnFolder(string path, FileSystemRights rights)
        {
            var folder = new DirectoryInfo(path);
            return new AccessDenial(() => folder.GetAccessControl(), security => folder.SetAccessControl((DirectorySecurity)security), rights);
        }

        public void Dispose()
        {
            var security = _read();
            _ = security.RemoveAccessRule(_rule);
            _write(security);
        }
    }

    // A key vault behind a revocable DelegateKeyProvider. Its first destroy fails as an unreachable vault does; every
    // later destroy records the key's name, and a destroyed key no longer resolves.
    private sealed class VaultThatRefusesTheFirstDestroy
    {
        private readonly List<string> _destroyed = [];
        private bool _refusedOnce;

        public IReadOnlyList<string> Destroyed => _destroyed;

        public DelegateKeyProvider Provider() => new(Resolve, Destroy);

        private byte[] Resolve(string name, int sizeInBytes) =>
            _destroyed.Contains(name, StringComparer.Ordinal)
                ? throw new CryptographicException($"The vault destroyed the key '{name}'.")
                : RecordingKeyProvider.DeterministicKey(name, sizeInBytes);

        private void Destroy(string name)
        {
            if (!_refusedOnce)
            {
                _refusedOnce = true;
                throw new CryptographicException("The vault could not be reached.");
            }

            _destroyed.Add(name);
        }
    }
}
