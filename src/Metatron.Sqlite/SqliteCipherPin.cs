using System.Globalization;
using System.Text;

namespace Metatron.Sqlite;

/// <summary>
/// Explicit at-rest cipher pin (Metatron ADR-0063). SQLite3MultipleCiphers selects the whole-file page cipher
/// from the <c>cipher</c> filename-URI parameter, which is applied before the key. Microsoft.Data.Sqlite issues
/// <c>PRAGMA key</c> from the <c>Password</c> connection keyword during <c>Open()</c>, and SQLite3MC requires
/// <c>PRAGMA cipher</c> to precede <c>PRAGMA key</c> — so the cipher must be pinned through the URI, not a
/// post-open pragma. Shared by <see cref="SqliteConnectionFactory"/> and the read-only inspector tool so both
/// open keyed databases under the same pinned cipher (no drift). Pinning explicitly (rather than inheriting the
/// bundle's default cipher) means a future bundle whose default changes can never silently re-cipher the store.
/// </summary>
internal static class SqliteCipherPin
{
    /// <summary>
    /// The pinned whole-file cipher (ADR-0063): <c>chacha20</c> — SQLite3MultipleCiphers' ChaCha20-Poly1305
    /// (sqleet) scheme, a 256-bit AEAD. Asserted at runtime by the cipher-pin test (<c>PRAGMA cipher</c> equals
    /// this) and is the value that was the e_sqlite3mc bundle default before the migration, so existing
    /// ChaCha20 databases keep opening after the swap.
    /// </summary>
    internal const string CipherName = "chacha20";

    /// <summary>
    /// The connection-string <c>Data Source</c> to use for a store: a SQLite filename URI carrying
    /// <c>?cipher=chacha20</c> when the store is encrypted and file-backed; otherwise the raw path/sentinel
    /// unchanged. An in-memory store has no page encryption to pin, and an unkeyed store has no cipher — both
    /// keep the raw value so the encrypted-at-rest guard, file-header reads, and error messages still see the
    /// real on-disk path rather than a URI.
    /// </summary>
    /// <param name="rawDataSource">The configured data source (a file path, a <c>:memory:</c> form, or a URI).</param>
    /// <param name="keyed">True when a non-empty password or a raw key is configured (the store is encrypted at rest).</param>
    internal static string DataSource(string rawDataSource, bool keyed)
    {
        if (!keyed || SqliteConnectionFactory.IsInMemory(rawDataSource))
            return rawDataSource;

        // A consumer may already pass a SQLite filename URI as the data source; append the cipher param rather
        // than wrapping it in a second `file:` (which SQLite would reject). Otherwise build the URI from the path: a
        // plain path that starts with another spelling of the scheme, such as FILE:ledger.db, is a file name to SQLite
        // (FileNamedDataSource.IsSqliteUri), and a query appended to it would name another file.
        if (FileNamedDataSource.IsSqliteUri(rawDataSource))
        {
            var separator = rawDataSource.Contains('?', StringComparison.Ordinal) ? '&' : '?';
            return rawDataSource + separator + "cipher=" + CipherName;
        }

        return FileUri(rawDataSource) + "?cipher=" + CipherName;
    }

    /// <summary>
    /// A SQLite filename URI (sqlite.org/uri.html) naming <paramref name="path"/>, without a query string. SQLite reads
    /// the text between <c>file://</c> and the next <c>/</c> as the URI's authority and accepts only an empty one or
    /// <c>localhost</c>, so a path whose encoded form starts with <c>//</c> is written after an empty authority:
    /// <c>file:</c> + <c>//</c> + <c>//server/share/db</c>. That covers a UNC path (<c>\\server\share\db</c>), a DOS
    /// device path (<c>\\?\C:\db</c>, <c>\\?\UNC\server\share\db</c>, <c>\\.\C:\db</c>) and a POSIX path that begins
    /// with two slashes. Written without the empty authority, <c>file://server/share/db</c> is refused ("invalid uri
    /// authority: server"), and <c>file://localhost/share/db</c> names a different, local path. Any other path follows
    /// <c>file:</c> directly, as it always has, so an existing store keeps the same URI.
    /// </summary>
    internal static string FileUri(string path)
    {
        var uriPath = EncodeUriPath(path);
        return uriPath.StartsWith("//", StringComparison.Ordinal) ? "file://" + uriPath : "file:" + uriPath;
    }

    /// <summary>
    /// Percent-encodes a filesystem path into the path portion of a SQLite filename URI (per sqlite.org/uri.html; the
    /// whole URI, with the authority a UNC or device path needs, is <see cref="FileUri"/>). SQLite ends the path at the
    /// first <c>?</c> (the query) or <c>#</c> (the fragment) and decodes every <c>%HH</c> escape in it to one byte, so
    /// <c>%</c>, <c>?</c> and <c>#</c> are escaped, and so are a space and every control character, which keeps the URI
    /// printable in an error message. An escaped character is written as its UTF-8 bytes, because SQLite reads the
    /// decoded path as UTF-8: a C1 control character (U+0080 to U+009F) is two bytes, and escaping its code point as one
    /// would name another file. Nothing else in the path is special to SQLite, so every other character, non-ASCII
    /// included, stays as it is. On Windows a backslash is a separator and becomes <c>/</c>; on every other system it is
    /// an ordinary character of a file name, and stays.
    /// </summary>
    internal static string EncodeUriPath(string path)
    {
        var windows = OperatingSystem.IsWindows();
        var builder = new StringBuilder(path.Length + 8);
        foreach (var ch in path)
        {
            if (ch == '\\' && windows)
                builder.Append('/');
            else if (ch is '%' or '?' or '#' or ' ' || char.IsControl(ch))
                AppendUtf8Escaped(builder, ch);
            else
                builder.Append(ch);
        }

        return builder.ToString();
    }

    // Appends "%HH" for each UTF-8 byte of `ch`. Every escaped character is a single UTF-16 unit (ASCII or a control
    // character), so an escape never splits a surrogate pair.
    private static void AppendUtf8Escaped(StringBuilder builder, char ch)
    {
        Span<byte> utf8 = stackalloc byte[4];
        var count = Encoding.UTF8.GetBytes([ch], utf8);
        foreach (var b in utf8[..count])
            builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
    }
}
