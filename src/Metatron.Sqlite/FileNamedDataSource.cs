using System.Diagnostics.CodeAnalysis;

namespace Metatron.Sqlite;

// A SQLite filename URI ("file:...", sqlite.org/uri.html) names no file until SQLite decodes it. RefuseUri refuses one
// rather than decode it: a decoding that differed from SQLite's in any corner (percent escapes, an authority, query
// parameters such as `vfs=`) would name files other than the ones SQLite opens. The scheme is matched as SQLite matches it
// (IsSqliteUri), so a file name that starts with another spelling of it, such as FILE:ledger.db on Linux, is not refused.
internal static class FileNamedDataSource
{
    // The scheme of a SQLite filename URI, in the one spelling SQLite reads as a URI.
    internal const string UriScheme = "file:";

    // Whether SQLite reads the data source as a filename URI. sqlite3ParseUri compares the first five bytes with "file:"
    // byte for byte, so "FILE:" or "File:" starts a plain file name (MEASURED through Microsoft.Data.Sqlite on Windows:
    // "file:/C:/dir/x.db" opened x.db, where "FILE:/C:/dir/x.db" and "File:/C:/dir/x.db" failed to open as file names).
    internal static bool IsSqliteUri(string dataSource) => dataSource.StartsWith(UriScheme, StringComparison.Ordinal);

    /// <summary>
    /// Throws <see cref="ArgumentException"/> when <paramref name="dataSource"/> is a SQLite <c>file:</c> URI (other than
    /// an in-memory one), naming <paramref name="operation"/>, the <paramref name="setting"/> that holds the data
    /// source, and the fix: give the database's plain path.
    /// </summary>
    internal static void RefuseUri(string? dataSource, string operation, string setting, string paramName)
    {
        // A missing data source is each operation's own error; only a URI is refused here.
        if (string.IsNullOrEmpty(dataSource)
            || !IsSqliteUri(dataSource)
            || SqliteConnectionFactory.IsInMemory(dataSource))
        {
            return;
        }

        var shown = ForMessage(dataSource);
        throw new ArgumentException(
            $"{operation} needs {setting} to be a plain file path, but '{shown}' is a SQLite 'file:' URI. "
            + "Give the database's plain path instead, for example 'C:\\data\\ledger.db' or '/var/lib/app/ledger.db'. An "
            + "encrypted store needs no URI: the adapter pins its cipher itself (ADR-0063).",
            paramName);
    }

    /// <summary>
    /// The data source as a message, a log line or a <c>StorePath</c> shows it: a SQLite <c>file:</c> URI up to its query
    /// or fragment, which is replaced by <c>?...</c>, any other data source whole, and null as null. A query can carry a
    /// key (<c>key=</c>, <c>hexkey=</c>), which never belongs in such a text. The shown form is its own shown form.
    /// </summary>
    [return: NotNullIfNotNull(nameof(dataSource))]
    internal static string? ForMessage(string? dataSource)
    {
        if (dataSource is null || !dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            return dataSource;

        var queryStart = dataSource.IndexOfAny(['?', '#']);
        return queryStart < 0 ? dataSource : dataSource[..queryStart] + "?...";
    }
}
