using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Metatron;
using Metatron.Sqlite;

namespace MetatronGameKit.Composition;

/*
  KeystoreSelector — picks where a campaign's keys live, and reports whether that choice can revoke keys.

  Why a game dev should care: crypto-shredding and the "true forgetting" ending only propagate (reach the
  vault, replicas, backups — every copy) when the key store can destroy a key-encryption key. The OS keystores
  (Windows DPAPI, macOS Keychain, Linux libsecret) can; the unprotected sidecar-file fallback cannot. So this
  returns (Provider, Revocable) and the game adapts: with Revocable=false, the Rite of Revocation is honestly
  unavailable and the ending says so in fiction (fail-loud, never silently weaker — a library rule made
  diegetic). This is the "no babysitting" promise in action: the game just works everywhere, and tells the
  truth about what this machine can do.

  The OS dispatch itself is the library's KeyProviderSelector.Select, so a fix there reaches the kit too. The
  policy around it is the kit's own: the library fails closed when no OS keystore is usable, while a game falls
  back to an unprotected sidecar file, loudly, so it stays playable.

  Key isolation is per-database. Each campaign (= one .db) gets its own key space, so shredding or revoking
  one campaign can never touch another:
    * DPAPI + the file fallback store keys as files in a per-database sidecar directory ("<db>.keys").
    * The Keychain/libsecret services are namespaced by a stable token derived from the database's full path.
  (Moving the .db without its keys makes it unreadable — the same crypto-erasure lesson as deleting the sidecar.)
*/
internal static class KeystoreSelector
{
    private const string ProbeKeyName = "metatron-gamekit-keystore-probe";

    // Appended to the database's full path to name its sidecar key directory ("<db>.keys"). A stored name: see
    // KeystoreOptionsFor.
    private const string KeyDirectorySuffix = ".keys";

    // The choice: which provider to use, and whether it supports propagating key revocation.
    internal readonly record struct KeystoreChoice(IKeyProvider Provider, bool Revocable);

    // Pick the best key store for this machine and this database. Tries the OS-native, revocable keystore
    // first; if none is usable, falls back — loudly, with the reason — to an unprotected sidecar file.
    // `bannerOutput` defaults to stderr (overridable for tests).
    internal static KeystoreChoice Select(string databasePath, TextWriter? bannerOutput = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(databasePath);

        var options = KeystoreOptionsFor(Path.GetFullPath(databasePath));

        var os = TryOperatingSystemKeystore(options, out var unavailableReason);
        if (os is not null)
            return new KeystoreChoice(os, Revocable: os is IRevocableKeyProvider { CanRevoke: true });

        return UnprotectedFallback(options.KeyDirectory, bannerOutput ?? Console.Error, unavailableReason);
    }

    // The sidecar directory that holds a database's keys under DPAPI and the file fallback. A game that deletes a
    // throwaway save asks for it here rather than spelling the convention itself, so the two cannot drift apart.
    internal static string KeyDirectory(string databasePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(databasePath);
        return Path.GetFullPath(databasePath) + KeyDirectorySuffix;
    }

    // The names that locate a campaign's keys: the sidecar key directory (DPAPI and the file fallback), the
    // macOS Keychain service, and the Linux Secret Service schema. Existing saves are found by exactly these
    // strings, so they never change: a different name is a different, empty key store, and the save would no
    // longer open.
    internal static KeyProviderSelectorOptions KeystoreOptionsFor(string fullPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(fullPath);

        var serviceNamespace = NamespaceToken(fullPath);
        return new KeyProviderSelectorOptions
        {
            KeyDirectory = fullPath + KeyDirectorySuffix,
            MacKeychainService = $"MetatronGameKit.{serviceNamespace}",
            LinuxSecretSchema = $"org.metatron.gamekit.{serviceNamespace}",
        };
    }

    // Attempt the OS-native keystore for this platform, proving it actually works (libsecret present, keychain
    // reachable, DPAPI usable) by minting then revoking a throwaway probe key. Returns null — so the caller
    // falls back — if the OS keystore is missing or unusable, with the reason for the fallback banner.
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Keystore probing must degrade to the unprotected fallback on ANY failure (libsecret absent, keychain locked, permission denied, DPAPI unusable) rather than crash the game. The fallback is loud and names the reason, so the degrade is never silent.")]
    internal static IKeyProvider? TryOperatingSystemKeystore(KeyProviderSelectorOptions options, out string? unavailableReason)
    {
        ArgumentNullException.ThrowIfNull(options);

        IKeyProvider? provider = null;
        try
        {
            provider = KeyProviderSelector.Select(options);

            // Prove the store functions on this box. A revocable provider can clean up its own probe.
            provider.GetOrCreateKey(ProbeKeyName);
            if (provider is IRevocableKeyProvider { CanRevoke: true } revocable)
                revocable.RevokeKey(ProbeKeyName);

            unavailableReason = null;
            return provider;
        }
        catch (PlatformNotSupportedException)
        {
            // The library's message tells an operator to configure an "unprotected" posture; the kit makes that
            // choice itself, so the player is told only what is missing.
            unavailableReason = "this operating system has no supported key store.";
            return null;
        }
        catch (Exception ex)
        {
            // Constructed-but-unusable providers (e.g. libsecret is IDisposable) must not leak on the fail path.
            (provider as IDisposable)?.Dispose();
            unavailableReason = ex.Message;
            return null;
        }
    }

    // The last resort: an unprotected sidecar-file key store, announced loudly. Keys sit beside the save with
    // no OS protection and true revocation is unavailable — the game turns Revocable=false into honest copy.
    // `unavailableReason`, when known, says why the OS key store could not be used.
    internal static KeystoreChoice UnprotectedFallback(string keyDirectory, TextWriter bannerOutput, string? unavailableReason = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(keyDirectory);
        ArgumentNullException.ThrowIfNull(bannerOutput);

        bannerOutput.WriteLine("!! No OS key store is available on this machine.");
        if (!string.IsNullOrWhiteSpace(unavailableReason))
        {
            // The library's own message: its key store refuses to fall back to weaker storage ("fails closed").
            // The fallback below is this sample's choice, made in the open, not the library's.
            bannerOutput.WriteLine($"!!   The OS key store said: {unavailableReason}");
        }

        bannerOutput.WriteLine("!!   So this sample chooses its demo fallback instead:");
        bannerOutput.WriteLine($"!!   Keys will be stored UNPROTECTED in a sidecar folder: {keyDirectory}");
        bannerOutput.WriteLine("!!   Fine for a demo, NOT for real secrets, and true (propagating) key");
        bannerOutput.WriteLine("!!   revocation is not available here.");

        return new KeystoreChoice(new UnprotectedFileKeyProvider(keyDirectory), Revocable: false);
    }

    // A stable, filesystem-safe token derived from the database's full path, used to namespace the Keychain /
    // libsecret services so two campaigns never share a key space. SHA-256 of the path, first 16 hex chars.
    private static string NamespaceToken(string fullPath)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(fullPath));
        return Convert.ToHexString(hash)[..16];
    }
}
