using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Metatron.Sqlite;

/// <summary>
/// Thrown when a <see cref="SqliteEventStore"/> opens a log whose schema version (<c>PRAGMA user_version</c>) this
/// release of Metatron does not read. A store stops when it finds a schema newer than this release's, so a newer log is
/// reported instead of misread: it checks the version it reads at open, before it fetches a key or sets the journal
/// mode, and the migrator checks every version it reads again, under its write lock too. A read-only open
/// (<see cref="SqliteDatabaseOptions.ReadOnly"/>, Metatron ADR-0101) never runs a migration, so it also reports an
/// older log instead of upgrading it; a version of 0 is also a file that holds no Metatron log yet. Derives from
/// <see cref="InvalidOperationException"/>, the base of <see cref="StoreOpenException"/>.
/// </summary>
[SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
    Justification = "Deliberate: this exception must always carry the store path and both versions, the facts a consumer "
        + "needs to act on it (mirrors StoreKeyMissingException and StoreOpenException).")]
public sealed class StoreSchemaVersionException : InvalidOperationException
{
    /// <summary>Creates the failure for the store at <paramref name="storePath"/>.</summary>
    /// <param name="storePath">The store path.</param>
    /// <param name="foundVersion">The schema version the log has.</param>
    /// <param name="supportedVersion">The schema version this release reads.</param>
    public StoreSchemaVersionException(string storePath, int foundVersion, int supportedVersion)
        : base(BuildMessage(FileNamedDataSource.ForMessage(storePath), foundVersion, supportedVersion))
    {
        StorePath = FileNamedDataSource.ForMessage(storePath);
        FoundVersion = foundVersion;
        SupportedVersion = supportedVersion;
    }

    /// <summary>The path of the store, as the message shows it: a SQLite <c>file:</c> URI up to its query or fragment, then <c>?...</c>.</summary>
    public string StorePath { get; }

    /// <summary>The schema version found in the log.</summary>
    public int FoundVersion { get; }

    /// <summary>The schema version this release of Metatron reads.</summary>
    public int SupportedVersion { get; }

    // The versions choose the words: only a read-only open refuses an older log, and it never writes (ADR-0101). A
    // newer log is refused at open or under the migrator's lock. On the second road this opener may already have
    // committed a migration before another release committed a newer one, so its words claim only what holds on both
    // roads: the opener stopped when it found the version, and wrote no event. The version alone cannot say which
    // program wrote it.
    private static string BuildMessage(string storePath, int foundVersion, int supportedVersion)
    {
        var found = foundVersion.ToString(CultureInfo.InvariantCulture);
        var supported = supportedVersion.ToString(CultureInfo.InvariantCulture);
        return foundVersion > supportedVersion
            ? $"Cannot open the Metatron store at '{storePath}': its schema version is {found}, newer than the " +
              $"{supported} this release reads. A newer Metatron, or another program, wrote it; if it was a newer " +
              "Metatron, open it with that release or a later one. This open stopped when it found that version, and wrote " +
              "no event."
            : $"Cannot read the Metatron store at '{storePath}' read-only: its schema version is {found}, and this release " +
              $"reads schema version {supported}. The log is older than this reader. A read-only open never upgrades a log: " +
              "open it once without ReadOnly, from the project that owns it, or read it with the Metatron release that wrote " +
              "it. Nothing was changed.";
    }
}
