namespace Metatron.Sqlite;

/// <summary>
/// One-time initialization of the SQLitePCLRaw native provider — the SQLite3MultipleCiphers build shipped by
/// <c>SQLite3MC.PCLRaw.bundle</c> (Metatron ADR-0063), which supports both encryption-at-rest and runtime
/// extension loading (Metatron ADR-0001). <c>Microsoft.Data.Sqlite.Core</c> does not register a provider on its
/// own, so every adapter entry point calls <see cref="EnsureInitialized"/> before opening a connection.
/// </summary>
/// <remarks>
/// The maintained <c>SQLite3MC.PCLRaw.bundle</c> ships a broad native RID set: Windows (x64/arm64/x86), glibc
/// Linux (x64/arm64/arm/…), <b>musl Linux (x64/arm64/arm — Alpine, now supported)</b>, macOS (x64/arm64), plus
/// Android/iOS/Mac Catalyst and browser-wasm. On a RID with no native build, <see cref="EnsureInitialized"/>
/// surfaces a native-load failure at the first open rather than failing silently.
/// </remarks>
internal static class SqliteProvider
{
    private static readonly Lock InitGate = new();
    private static bool _initialized;

    /// <summary>Initializes the native provider exactly once; subsequent calls are cheap no-ops.</summary>
    internal static void EnsureInitialized()
    {
        // Fast path: a volatile read avoids taking the lock once initialized.
        if (Volatile.Read(ref _initialized))
            return;

        lock (InitGate)
        {
            if (_initialized)
                return;
            // Init() throws on a real native-load failure (e.g. the SQLite3MultipleCiphers binary is missing
            // for this RID or was trimmed away). Set the flag only after it succeeds — otherwise a poisoned
            // flag would make every later Open() skip re-init and fail with a confusing "no provider
            // registered" instead of surfacing this load error, and a transient failure could never recover.
            SQLitePCL.Batteries_V2.Init();
            _initialized = true;
        }
    }
}
