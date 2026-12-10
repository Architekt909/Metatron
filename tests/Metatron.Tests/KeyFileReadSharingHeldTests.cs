using System.Runtime.Versioning;
using System.Security.Cryptography;
using FluentAssertions.Execution;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Key file reads on the public roads: racing first mints of one name through fresh file providers, and an encrypted
/// store opened while another handle holds its key files with delete access.
/// </summary>
[Trait("Platform", "Windows")] // the share checks are Windows share modes; these facts skip elsewhere
public sealed class KeyFileReadSharingHeldTests
{
    private const string KeyName = "k";
    private const string DatabaseKeyName = "db";
    private const int FoldersPerKind = 4;
    private const int RacersPerFolder = 8;
    private const int Rounds = 300;

    private enum ProviderKind
    {
        Unprotected,
        Dpapi,
    }

    [SkippableFact]
    [SupportedOSPlatform("windows")] // DPAPI runs only on Windows, and the fact skips elsewhere
    public async Task Racing_first_mints_of_one_name_return_the_key_on_disk_to_every_racer_of_every_round()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "DPAPI is Windows-only.");

        // Each round gives every folder a fresh empty directory, and folders alternate between the two provider kinds.
        // Every racer makes a fresh provider on its folder's directory and mints the one name, all racers of the round
        // released by the barrier at once.
        using var root = new TempDirectory("metatron-keyrace-", create: true);
        var folders = FoldersPerKind * 2;
        var racers = folders * RacersPerFolder;
        var keys = new byte[]?[Rounds, racers];
        var errors = new Exception?[Rounds, racers];
        using var start = new Barrier(racers);

        var mints = Enumerable.Range(0, racers)
            .Select(racer => Task.Factory.StartNew(
                () =>
                {
                    var folder = racer / RacersPerFolder;
                    for (var round = 0; round < Rounds; round++)
                    {
                        start.SignalAndWait();
                        try
                        {
                            keys[round, racer] = Provider(KindOf(folder), RoundFolder(root.Path, round, folder)).GetOrCreateKey(KeyName);
                        }
                        catch (Exception ex)
                        {
                            errors[round, racer] = ex;
                        }
                    }
                },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))
            .ToArray();

        // A deadline for a hung racer only; it bounds no measured time.
        await Task.WhenAll(mints).WaitAsync(TimeSpan.FromMinutes(10));

        var faults = new List<string>();
        for (var round = 0; round < Rounds; round++)
        {
            for (var folder = 0; folder < folders; folder++)
            {
                var folderRacers = Enumerable.Range(folder * RacersPerFolder, RacersPerFolder).ToList();
                foreach (var racer in folderRacers)
                {
                    if (errors[round, racer] is { } error)
                        faults.Add($"round {round}, {KindOf(folder)} racer {racer}: {error.GetType().Name}: {error.Message}");
                }

                // The key on disk is read only when a racer returned a key, so a folder where every mint failed
                // reports the racers' own errors.
                var returned = folderRacers.Where(racer => errors[round, racer] is null).ToList();
                if (returned.Count == 0)
                    continue;

                var onDisk = KeyOnDisk(KindOf(folder), RoundFolder(root.Path, round, folder));
                foreach (var racer in returned)
                {
                    if (!keys[round, racer]!.SequenceEqual(onDisk))
                        faults.Add($"round {round}, {KindOf(folder)} racer {racer}: returned a key that is not the key on disk");
                }
            }
        }

        faults.Should().BeEmpty("every racer of every round returns the one key its folder holds");
    }

    [SkippableFact]
    [SupportedOSPlatform("windows")] // DPAPI runs only on Windows, and the fact skips elsewhere
    public void A_dpapi_keyed_encrypted_store_opens_and_reads_its_events_while_its_key_files_are_held_with_delete_access()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "DPAPI is Windows-only.");

        using var keyDir = new TempDirectory("metatron-keyshare-store-");
        using var db = new TempDbPath();
        string[] payloads = ["""{"n":1}""", """{"n":2}"""];
        using (var store = OpenMinting(db.DbFile, keyDir.Path))
        {
            foreach (var payload in payloads)
                store.Append(new EventData { StreamId = "s", Kind = "test.n.v1", Payload = payload, SchemaVersion = 1 });
        }

        var keyFiles = Directory.GetFiles(keyDir.Path, "*.key");
        keyFiles.Should().NotBeEmpty("the store and its database password are keyed from this folder");
        var holders = new List<FileStream>();
        try
        {
            foreach (var keyFile in keyFiles)
                holders.Add(HoldWithDeleteAccess(keyFile));

            string[]? mintingRead = null;
            string[]? lookingUpRead = null;
            var minting = () => { mintingRead = ReadPayloads(OpenMinting(db.DbFile, keyDir.Path)); };
            var lookingUp = () => { lookingUpRead = ReadPayloads(OpenLookingUp(db.DbFile, keyDir.Path)); };

            using (new AssertionScope())
            {
                minting.Should().NotThrow("a store keyed by GetOrCreateKey opens beside handles that hold read and delete access");
                lookingUp.Should().NotThrow("a store keyed by the lookup opens beside handles that hold read and delete access");
            }

            mintingRead.Should().Equal(payloads, "the store keyed by GetOrCreateKey reads its events");
            lookingUpRead.Should().Equal(payloads, "the store keyed by the lookup reads its events");
        }
        finally
        {
            foreach (var holder in holders)
                holder.Dispose();
        }
    }

    private static ProviderKind KindOf(int folder) => folder % 2 == 0 ? ProviderKind.Unprotected : ProviderKind.Dpapi;

    private static string RoundFolder(string root, int round, int folder) => Path.Combine(root, $"{round}-{folder}");

    [SupportedOSPlatform("windows")] // DPAPI runs only on Windows
    private static IKeyProvider Provider(ProviderKind kind, string folder) =>
        kind == ProviderKind.Dpapi ? new DpapiKeyProvider(folder) : new UnprotectedFileKeyProvider(folder);

    [SupportedOSPlatform("windows")] // DPAPI runs only on Windows
    private static byte[] KeyOnDisk(ProviderKind kind, string folder)
    {
        var stored = File.ReadAllBytes(Path.Combine(folder, KeyName + ".key"));
        return kind == ProviderKind.Dpapi
            ? ProtectedData.Unprotect(stored, optionalEntropy: null, DataProtectionScope.CurrentUser)
            : stored;
    }

    // FileOptions.DeleteOnClose is CreateFileW's FILE_FLAG_DELETE_ON_CLOSE, which refuses another open of the file that
    // does not share delete. This handle reads and shares read.
    private static FileStream HoldWithDeleteAccess(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.DeleteOnClose);

    // The database password is the hex of the provider's key, and the same provider keys the chain and the payloads.
    [SupportedOSPlatform("windows")] // DPAPI runs only on Windows
    private static SqliteEventStore OpenMinting(string dbFile, string keyDir)
    {
        var keys = new DpapiKeyProvider(keyDir);
        var databaseKey = keys.GetOrCreateKey(DatabaseKeyName);
        try
        {
            return Open(new SqliteDatabaseOptions { DataSource = dbFile, Password = Convert.ToHexString(databaseKey), Pooling = false }, keys);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(databaseKey);
        }
    }

    [SupportedOSPlatform("windows")] // DPAPI runs only on Windows
    private static SqliteEventStore OpenLookingUp(string dbFile, string keyDir)
    {
        var keys = new DpapiKeyProvider(keyDir);
        var password = SqliteDatabaseKey.GetExistingPassword(keys, DatabaseKeyName, dbFile);
        return Open(new SqliteDatabaseOptions { DataSource = dbFile, Password = password, Pooling = false, NeverMintKeys = true }, keys);
    }

    private static SqliteEventStore Open(SqliteDatabaseOptions options, IKeyProvider keys) =>
        new(new SqliteConnectionFactory(options), new ManualClock(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)),
            new MonotonicIdGenerator(), chainKeyProvider: keys, payloadKeyProvider: keys);

    private static string[] ReadPayloads(SqliteEventStore store)
    {
        using (store)
            return [.. store.ReadFrom(0).Select(e => e.Payload)];
    }
}
