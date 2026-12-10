using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Metatron.Sqlite;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Cross-process first-mint safety for the Linux libsecret provider (Metatron ADR-0079 §2). The Secret Service
/// <c>store</c> is replace-only, so two processes racing the FIRST creation of a key could mint different keys and
/// orphan the loser's ciphertext. The provider serializes the mint with an <c>flock(2)</c> advisory lock and
/// re-reads under it. These run only on Linux, where the lock exists; the provider's test also needs an unlocked Secret
/// Service (for example a headless gnome-keyring) and skips with a reason without one. Every lock file is made in a temp
/// directory of the test.
/// </summary>
[Collection("OsKeystore")] // serialized with the other keystore-touching classes — one shared Secret Service
public sealed class LibsecretMintRaceTests
{
    private static readonly string TestNamespace = "metatron-test-" + Guid.NewGuid().ToString("N")[..12];

    // The ceiling on every wait that must complete; it only bounds a genuinely broken build.
    private static readonly TimeSpan HangCeiling = TimeSpan.FromSeconds(15);

    // How long a wait that must NOT complete is given before the test concludes it is blocked. A pass on the correct
    // build never depends on it: the blocked wait cannot complete until the test releases the lock.
    private static readonly TimeSpan BlockedProbe = TimeSpan.FromMilliseconds(300);

    // How long a secret-tool call may run before the test stops waiting for it.
    private const int SecretToolTimeoutMs = 5_000;

    [Fact]
    public async Task Cross_process_mint_lock_serializes_concurrent_first_mints()
    {
        if (!OperatingSystem.IsLinux())
            return; // flock is the POSIX primitive the lock is built on; it is only ever taken on Linux.

        const string schema = "org.metatron.test.mintlock";
        var name = "k-" + Guid.NewGuid().ToString("N");
        var order = new ConcurrentQueue<string>();
        using var locks = new TempDirectory("metatron-mintlock-");
        var location = new MintLockLocation(locks.Path, LegacyDirectory: null);

        // The test holds the lock as A; B may only enter AFTER A releases. Two SEPARATE Acquire calls open two
        // descriptors on one lock file, so flock(LOCK_EX) makes the second block — exactly the cross-process case
        // (distinct descriptors), reproduced in-process where it is deterministic to assert. B is observed to be
        // still waiting while A holds the lock; with a lock that did not exclude, B would acquire at once.
        var lockA = CrossProcessMintLock.Acquire(location, schema, name);
        Task b;
        try
        {
            order.Enqueue("A-acquired");
            b = Task.Factory.StartNew(
                () =>
                {
                    using var lockB = CrossProcessMintLock.Acquire(location, schema, name); // BLOCKS until A releases
                    order.Enqueue("B-acquired");
                },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            (await Task.WhenAny(b, Task.Delay(BlockedProbe))).Should().NotBeSameAs(b,
                "B's Acquire must block while A holds the lock");
            order.Enqueue("A-releasing"); // enqueued BEFORE A's lock is released below
        }
        finally
        {
            lockA.Dispose();
        }

        (await Task.WhenAny(b, Task.Delay(HangCeiling))).Should().BeSameAs(b, "B acquires once A has released");
        await b;

        // B cannot acquire until A has released — so B-acquired comes strictly after A-releasing.
        order.Should().Equal("A-acquired", "A-releasing", "B-acquired");
    }

    [SkippableFact]
    [SuppressMessage("Interoperability", "CA1416",
        Justification = "LibsecretKeyProvider is constructed and used only behind the OperatingSystem.IsLinux() guard above; the analyzer cannot see the guard flow through the Task.Run lambda.")]
    public async Task GetOrCreateKey_converges_on_a_key_another_process_minted_first()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var (locked, reason) = OsKeystoreAvailabilityProbe.ProbeKeystore(TestNamespace);
        Skip.If(locked, reason);

        var schema = $"org.metatron.test.{TestNamespace}";
        var name = "converge-" + Guid.NewGuid().ToString("N");
        var winnerKey = RandomNumberGenerator.GetBytes(32); // the key "the process that wins the race" stores

        using var locks = new TempDirectory("metatron-mintlock-");
        var location = new MintLockLocation(locks.Path, LegacyDirectory: null);
        using var provider = new LibsecretKeyProvider(schema, location);

        byte[]? result = null;
        Exception? failure = null;

        // Hold the cross-process mint lock so the provider's first mint blocks at Acquire — standing in for another
        // process being mid-mint. The provider's first lookup finds nothing (the key is absent), then it waits.
        var held = CrossProcessMintLock.Acquire(location, schema, name);
        var minter = Task.Run(() =>
        {
            try { result = provider.GetOrCreateKey(name); }
            catch (Exception ex) { failure = ex; }
        });

        try
        {
            // Give the minter time to pass the absent first lookup and block on the held lock. It must not complete
            // while the lock is held, however long it is given.
            (await Task.WhenAny(minter, Task.Delay(BlockedProbe))).Should().NotBeSameAs(minter,
                "the first mint must BLOCK while another holder owns the cross-process lock");

            // The winner stores its key under the same schema+name (base64, exactly as the provider stores it).
            StoreViaSecretTool(schema, name, Convert.ToBase64String(winnerKey));
        }
        finally
        {
            held.Dispose(); // release — the provider now re-reads UNDER the lock and converges on the winner
        }

        await minter.WaitAsync(HangCeiling); // completes, or a hang surfaces as TimeoutException → fail
        failure.Should().BeNull("the provider must complete cleanly, not throw");
        result.Should().Equal(winnerKey,
            "the provider re-read under the lock and returned the winner's key — it did not mint a divergent one");

        KeystoreCleanup.ClearLibsecret(schema, name);
    }

    // Stores a secret via the secret-tool CLI (an independent Secret Service client that does NOT take the mint
    // lock), so a value can be injected while the provider is blocked. secret-tool reads the secret from stdin.
    private static void StoreViaSecretTool(string schema, string name, string base64Value)
    {
        var info = new ProcessStartInfo("secret-tool")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "store", "--label", $"Metatron test {name}", "xdg:schema", schema, "name", name })
            info.ArgumentList.Add(argument);

        using var process = Process.Start(info)
            ?? throw new InvalidOperationException("could not start secret-tool");
        process.StandardInput.Write(base64Value); // no trailing newline — the base64 must round-trip exactly
        process.StandardInput.Close();
        process.WaitForExit(SecretToolTimeoutMs);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"secret-tool store failed ({process.ExitCode}): {process.StandardError.ReadToEnd()}");
    }
}
