using System.Runtime.InteropServices;
using Metatron;

namespace Metatron.Sqlite;

/// <summary>
/// Selects the right <see cref="IKeyProvider"/> for the current operating system — a fail-closed switch over
/// Metatron's OS-native providers (<see cref="DpapiKeyProvider"/> on Windows, <see cref="MacKeychainKeyProvider"/>
/// on macOS, <see cref="LibsecretKeyProvider"/> on Linux), with an explicit "unprotected" posture that opts into
/// the insecure <see cref="UnprotectedFileKeyProvider"/> for headless/CI hosts with no OS keystore (Metatron
/// ADR-0014 / ADR-0083).
/// </summary>
/// <remarks>
/// <para>This consolidates a policy every Metatron consumer would otherwise hand-roll identically (the GameKit sample
/// among them): a public home for the OS dispatch, so a bug in it (a posture matched too loosely, a missing platform
/// guard) is fixed once for everyone rather than in each copy.</para>
/// <para><b>Fail-closed, on purpose.</b> On a platform with no OS keystore the provider is never silently
/// downgraded to an unprotected file — that at-rest-security decision is the operator's, made explicitly by
/// setting <see cref="KeyProviderSelectorOptions.Posture"/> to <see cref="UnprotectedPosture"/>. An unknown OS
/// throws <see cref="PlatformNotSupportedException"/> rather than guessing.</para>
/// <para><b>Disposal.</b> The returned provider may implement <see cref="IDisposable"/> (the Linux libsecret
/// provider owns a native schema handle); the caller owns its lifetime and must dispose it.</para>
/// </remarks>
public static class KeyProviderSelector
{
    /// <summary>
    /// The <see cref="KeyProviderSelectorOptions.Posture"/> token — matched trimmed and case-insensitively —
    /// that forces the insecure <see cref="UnprotectedFileKeyProvider"/>. Any other value falls through to the OS
    /// keystore, so a typo can never silently weaken the at-rest posture.
    /// </summary>
    public const string UnprotectedPosture = "unprotected";

    /// <summary>
    /// Returns the key provider for this machine per <paramref name="options"/>. When
    /// <see cref="KeyProviderSelectorOptions.Posture"/> is <see cref="UnprotectedPosture"/> the insecure file
    /// provider is returned on every OS; otherwise the OS-native keystore provider is chosen. The returned
    /// provider may be <see cref="IDisposable"/> (Linux libsecret) — the caller owns its disposal.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><see cref="KeyProviderSelectorOptions.KeyDirectory"/> is null or blank.</exception>
    /// <exception cref="PlatformNotSupportedException">
    /// The current OS has no supported keystore and the posture is not <see cref="UnprotectedPosture"/>.
    /// </exception>
    public static IKeyProvider Select(KeyProviderSelectorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.KeyDirectory))
            throw new ArgumentException("KeyProviderSelectorOptions.KeyDirectory must be a non-blank path.", nameof(options));

        // Explicit unprotected posture first (headless / CI / a smoke test): store the key unprotected in a sidecar
        // file. The optional log sink lets the provider's one-time insecurity warning surface in logs (ADR-0040).
        if (IsUnprotected(options.Posture))
            return new UnprotectedFileKeyProvider(options.KeyDirectory, options.LogSink);

        // OS-native keystore, constructed under a direct OperatingSystem guard: it satisfies the platform-
        // compatibility analyzer (CA1416) AND matches each provider's own [SupportedOSPlatform] ctor guard
        // (ADR-0050) exactly, so an off-platform construction is impossible to reach.
        if (OperatingSystem.IsWindows())
            return new DpapiKeyProvider(options.KeyDirectory);
        if (OperatingSystem.IsMacOS())
            return new MacKeychainKeyProvider(NullIfBlank(options.MacKeychainService) ?? MacKeychainKeyProvider.DefaultService);
        if (OperatingSystem.IsLinux())
            return new LibsecretKeyProvider(NullIfBlank(options.LinuxSecretSchema) ?? LibsecretKeyProvider.DefaultSchemaName);

        throw new PlatformNotSupportedException(
            $"No OS key store for this platform ({RuntimeInformation.OSDescription}). Set the key-provider " +
            $"posture to \"{UnprotectedPosture}\" to store the key in a sidecar file (headless/CI).");
    }

    /// <summary>
    /// A one-line, secret-free description of what <see cref="Select"/> will choose on this machine for the given
    /// <paramref name="options"/> — for a consumer's startup diagnostics, so a cross-platform failure names the
    /// provider it picked rather than a bare stack trace. Never touches the keystore.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public static string Describe(KeyProviderSelectorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (IsUnprotected(options.Posture))
            return $"unprotected-file (posture=\"{UnprotectedPosture}\")";
        if (OperatingSystem.IsWindows())
            return "windows-dpapi";
        // The fallbacks use the providers' own default-namespace constants (not copied literals) so Describe names
        // exactly the namespace Select would construct, and a change to a provider default can't silently drift this.
        if (OperatingSystem.IsMacOS())
            return $"macos-keychain (service={NullIfBlank(options.MacKeychainService) ?? MacKeychainKeyProvider.DefaultService})";
        if (OperatingSystem.IsLinux())
            return $"linux-libsecret (schema={NullIfBlank(options.LinuxSecretSchema) ?? LibsecretKeyProvider.DefaultSchemaName})";
        return $"UNSUPPORTED-OS (set posture=\"{UnprotectedPosture}\")";
    }

    // Only the exact token "unprotected" (trimmed, case-insensitive) opts into the insecure provider; a typo or any
    // other value falls through to the OS keystore — the posture can never be weakened by accident.
    private static bool IsUnprotected(string? posture) =>
        string.Equals(posture?.Trim(), UnprotectedPosture, StringComparison.OrdinalIgnoreCase);

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;
}

/// <summary>
/// Inputs for <see cref="KeyProviderSelector.Select"/> and <see cref="KeyProviderSelector.Describe"/>.
/// </summary>
public sealed class KeyProviderSelectorOptions
{
    /// <summary>
    /// Directory where the file-backed providers keep their key material — the Windows DPAPI-protected blob and the
    /// unprotected fallback. Required (the OS-keystore providers ignore it).
    /// </summary>
    public required string KeyDirectory { get; init; }

    /// <summary>
    /// The at-rest posture, typically the value the consumer read from its own environment variable (e.g.
    /// <c>MYAPP_KEY_PROVIDER</c> — Metatron never hardcodes a consumer's variable name).
    /// <see cref="KeyProviderSelector.UnprotectedPosture"/> (trimmed, case-insensitive) forces the insecure
    /// file provider; null, blank, or anything else selects the OS keystore.
    /// </summary>
    public string? Posture { get; init; }

    /// <summary>
    /// macOS Keychain service name that namespaces this consumer's keys on the shared user Keychain. Null/blank
    /// uses the <see cref="MacKeychainKeyProvider.DefaultService"/> default — set a distinct name when several
    /// Metatron consumers run on one machine, or their Keychain items collide (the Keychain is per-user global).
    /// </summary>
    public string? MacKeychainService { get; init; }

    /// <summary>
    /// Linux Secret Service schema id (dotted) that namespaces this consumer's keys. Null/blank uses the
    /// <see cref="LibsecretKeyProvider.DefaultSchemaName"/> default — set a distinct id per consumer to
    /// avoid collision on the shared Secret Service.
    /// </summary>
    public string? LinuxSecretSchema { get; init; }

    /// <summary>
    /// Optional diagnostic sink handed to the unprotected fallback so its one-time insecurity warning (ADR-0040)
    /// can surface in logs. Ignored by the OS-keystore providers.
    /// </summary>
    public ILogSink? LogSink { get; init; }
}
