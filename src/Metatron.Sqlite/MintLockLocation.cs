using System.Security.Cryptography;

namespace Metatron.Sqlite;

/// <summary>
/// The directories of the first-mint locks (Metatron ADR-0118). <see cref="ForCurrentUser"/> builds
/// <see cref="PrimaryDirectory"/> from the home directory the user database records for the current user id, never from
/// the environment, and <see cref="LegacyDirectory"/> from this process's environment by the rule before ADR-0118.
/// </summary>
/// <param name="PrimaryDirectory">The directory of the striped lock files.</param>
/// <param name="LegacyDirectory">The directory of the per-key lock file of the earlier rule, or <see langword="null"/> for
/// none.</param>
internal sealed record MintLockLocation(string PrimaryDirectory, string? LegacyDirectory)
{
    /// <summary>The folder inside the home directory that holds <see cref="LockFolderName"/>.</summary>
    internal const string CacheFolderName = ".cache";

    /// <summary>The folder that holds the lock files.</summary>
    internal const string LockFolderName = "metatron";

    /// <summary>
    /// The location for the current user: the primary directory from the user database's home directory for
    /// <c>getuid()</c>, the legacy directory from this process's environment. It creates nothing.
    /// </summary>
    /// <exception cref="CryptographicException">The user database has no entry for the user id, its home directory is
    /// empty or not an absolute path, or the lookup failed.</exception>
    internal static MintLockLocation ForCurrentUser()
    {
        var uid = Posix.GetUid();
        string? home;
        try
        {
            home = Posix.GetPasswdHome(uid);
        }
        catch (IOException ex)
        {
            throw new CryptographicException(
                $"Could not read the user database entry for user id {uid}: {ex.Message} Failing closed: without the lock "
                + "two processes could create different keys under one name.", ex);
        }

        if (home is null)
        {
            throw new CryptographicException(
                $"The user database has no entry for user id {uid}, so there is no home directory to hold the key-mint lock. "
                + "Failing closed: without the lock two processes could create different keys under one name. Run as a "
                + "user with an entry in the user database.");
        }

        return FromPasswdHome(uid, home) with { LegacyDirectory = LegacyDirectoryFromEnvironment() };
    }

    /// <summary>
    /// The location whose primary directory is <see cref="LockFolderName"/> inside <see cref="CacheFolderName"/> inside
    /// <paramref name="passwdHome"/>, with no legacy directory.
    /// </summary>
    /// <exception cref="CryptographicException"><paramref name="passwdHome"/> is null, empty or not an absolute path.</exception>
    internal static MintLockLocation FromPasswdHome(uint uid, string? passwdHome) =>
        string.IsNullOrEmpty(passwdHome) || !Path.IsPathFullyQualified(passwdHome)
            ? throw new CryptographicException(
                $"The user database gives user id {uid} the home directory '{passwdHome}', which is not an absolute path, "
                + "so it cannot hold the key-mint lock. Failing closed: without the lock two processes could create "
                + "different keys under one name. Give the user an absolute home directory.")
            : new MintLockLocation(Path.Combine(passwdHome, CacheFolderName, LockFolderName), LegacyDirectory: null);

    /// <summary>
    /// The lock directory of the rule before ADR-0118: <see cref="LockFolderName"/> inside <c>XDG_RUNTIME_DIR</c> when
    /// that directory exists, else inside <c>XDG_CACHE_HOME</c>, else inside <see cref="CacheFolderName"/> in
    /// <c>HOME</c>, else inside the temp directory. It reads this process's environment, so two processes may compute
    /// different directories.
    /// </summary>
    internal static string LegacyDirectoryFromEnvironment()
    {
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrEmpty(runtime) && Directory.Exists(runtime))
            return Path.Combine(runtime, LockFolderName);

        var cache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        if (string.IsNullOrEmpty(cache))
        {
            var home = Environment.GetEnvironmentVariable("HOME");
            cache = string.IsNullOrEmpty(home) ? Path.GetTempPath() : Path.Combine(home, CacheFolderName);
        }

        return Path.Combine(cache, LockFolderName);
    }
}
