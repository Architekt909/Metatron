using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Metatron;

namespace Metatron.Sqlite;

/// <summary>
/// <b>Insecure by design — the name is the warning.</b> An <see cref="IKeyProvider"/> that stores raw key
/// bytes in plain files with no operating-system protection (Metatron ADR-0014). Anyone who can read the
/// directory can read every key. It exists for exactly one situation: containers/CI where no OS keystore
/// (DPAPI, Keychain, Secret Service) is available and the threat model accepts filesystem-level exposure.
/// On Unix the key files are created owner-read/write only (0600) — a courtesy, not protection. Never
/// choose this where <c>DpapiKeyProvider</c>, <c>MacKeychainKeyProvider</c>, or
/// <c>LibsecretKeyProvider</c> can run.
/// </summary>
/// <remarks>
/// The class name is the only warning by default. Supply an <see cref="ILogSink"/> to also get a one-time
/// runtime <see cref="LogLevel.Warning"/> the first time a key is read, naming the risk — useful for
/// spotting an accidental production wiring in logs. The warning is best-effort diagnostics and never
/// blocks key access.
/// </remarks>
public sealed class UnprotectedFileKeyProvider : IKeyLookup
{
    private readonly string _directory;
    private readonly ILogSink? _logSink;
    // One-time gate for the insecurity warning: 0 = not yet warned, 1 = warned. Interlocked so a single
    // warning is emitted even under concurrent first calls (the provider is otherwise thread-safe).
    private int _warned;

    /// <summary>Creates a provider that stores raw, unprotected key files under <paramref name="directory"/>.</summary>
    /// <param name="directory">Directory for the raw key files (created if absent).</param>
    /// <param name="logSink">
    /// Optional diagnostic sink (Metatron's <see cref="ILogSink"/> port). When supplied, the provider emits a
    /// one-time <see cref="LogLevel.Warning"/> on first key use naming the insecurity. <c>null</c> (the
    /// default) keeps the historical behavior — the class name is the only warning — so existing consumers are
    /// unaffected.
    /// </param>
    public UnprotectedFileKeyProvider(string directory, ILogSink? logSink = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        _directory = directory;
        _logSink = logSink;
    }

    /// <inheritdoc/>
    /// <remarks>GetOrCreateKey creates a missing key folder and mints a new key whenever no key file is found there, so a
    /// key folder whose volume is not mounted can receive a new key; an existing deployment should open with the lookup
    /// that refuses an absent key (<see cref="TryGetKey"/>, which <see cref="SqliteDatabaseOptions.NeverMintKeys"/>
    /// uses).</remarks>
    public byte[] GetOrCreateKey(string name, int sizeInBytes = KeyMaterial.DefaultKeyBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sizeInBytes);
        WarnOnceIfInsecure();

        DurableFileSystem.CreateDirectoryDurably(_directory);
        // The same name-to-file mapping as DpapiKeyProvider, so a name with a character this OS forbids in a file name
        // (a per-scope key on Windows) is stored rather than refused.
        var path = Path.Combine(_directory, KeyMaterial.FileNameFor(name) + ".key");

        // Durable, atomic, first-writer-wins (ADR-0079): a key this call creates is handed back only once its entry is
        // durable, and a creator that loses the race reads the winner's key instead of replacing it. A stored key of the
        // wrong length (truncated or tampered) is refused, because a short key would silently weaken HMAC and encryption.
        return KeyFileMint.GetOrCreate(
            path,
            () =>
            {
                var key = RandomNumberGenerator.GetBytes(sizeInBytes);
                return new KeyFileMint.MintedKey(key, key);
            },
            stored => KeyMaterial.RequireLength(stored, sizeInBytes, $"The key file '{path}'"));
    }

    /// <inheritdoc/>
    public bool CanLookUp => true;

    /// <inheritdoc/>
    /// <remarks>Reads the file without creating the key folder or a file (ADR-0100). Absence is what the operating
    /// system reports for this exact path, never an existence check, so a denied or held file is not reported as
    /// absent; a key file that is a link through which no file was found throws, naming the link and its target. A file
    /// of the wrong length throws, exactly as on <see cref="GetOrCreateKey"/>.</remarks>
    public bool TryGetKey(string name, int sizeInBytes, [NotNullWhen(true)] out byte[]? key)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sizeInBytes);
        WarnOnceIfInsecure();

        var path = Path.Combine(_directory, KeyMaterial.FileNameFor(name) + ".key");
        var bytes = KeyMaterial.ReadKeyFileIfPresent(path, name);
        if (bytes is null)
        {
            key = null;
            return false;
        }

        key = KeyMaterial.RequireLength(bytes, sizeInBytes, $"The key file '{path}'");
        return true;
    }

    // Emit the insecurity warning exactly once, through the injected sink, the first time a key is touched.
    // The class name warns at compile time; this surfaces an accidental production wiring at runtime
    // in the logs. Interlocked.Exchange makes it fire once even under concurrent first calls; a null sink is a
    // no-op (the default — historical behavior preserved). Never throws: a diagnostic must not break key access.
    private void WarnOnceIfInsecure()
    {
        if (_logSink is null)
            return;
        if (Interlocked.Exchange(ref _warned, 1) != 0)
            return;

        _logSink.Log(
            LogLevel.Warning,
            $"UnprotectedFileKeyProvider is in use (key directory '{_directory}'): encryption keys are stored as "
            + "RAW, UNPROTECTED files with no OS keystore: anyone who can read the directory can read every key. "
            + "This is insecure by design and intended only for containers/CI with no keystore. For production, "
            + "use DpapiKeyProvider (Windows), MacKeychainKeyProvider (macOS), or LibsecretKeyProvider (Linux).");
    }
}
