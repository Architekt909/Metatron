using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Metatron.Samples.Quickstart;

/// <summary>
/// The tour's own database: its password, and the test that decides whether an existing file is one the tour wrote, so
/// the tour replaces only its own previous database and never a file a user cares about.
/// </summary>
internal static class TourDatabase
{
    /// <summary>
    /// The whole-file encryption password, hard-coded for this demo. Production code derives it from an
    /// <c>IKeyProvider</c> (DPAPI, Keychain, libsecret) and never writes it in source.
    /// </summary>
    public const string Password = "quickstart-demo-key";

    // The whole-file cipher Metatron.Sqlite pins for an encrypted store: SQLite3MultipleCiphers' ChaCha20-Poly1305.
    private const string Cipher = "chacha20";

    // SQLite result codes this check tells apart (https://sqlite.org/rescode.html). SQLITE_NOTADB: not a database, or,
    // under SQLite3MultipleCiphers, a database encrypted under another password or none. SQLITE_READONLY (and its
    // extended codes): reading needs a write first, such as recovering a log an interrupted program left beside it.
    private const int NotADatabase = 26;
    private const int ReadOnly = 8;

    /// <summary>
    /// Whether the existing file at <paramref name="path"/> is a database this tour wrote: it opens under the tour's
    /// password and holds Metatron's events table. The proof is the file itself, so a database from a run that stopped
    /// before it wrote its trace is still recognised, and a file of another origin passes only if it was encrypted under
    /// this same demo password and holds the same table, whatever its name. Otherwise
    /// <paramref name="reason"/> says why not.
    /// </summary>
    public static bool IsTourDatabase(string path, out string reason)
    {
        // The library's own connection factory would open the file read-write, so this opens it read-only and reads only the schema.
        try
        {
            using var connection = OpenReadOnly(path);
            using var command = connection.CreateCommand();

            // One row when a table named events exists, none otherwise. This is the first read of page 1, so a file that
            // is not a database, or one encrypted under another password or none, fails here with SQLITE_NOTADB.
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'events';";
            if (command.ExecuteScalar() is null)
            {
                reason = "it opens with the tour's password but holds no Metatron event log";
                return false;
            }

            reason = "";
            return true;
        }
        catch (SqliteException ex)
        {
            reason = ex.SqliteErrorCode switch
            {
                NotADatabase => "it is not a database encrypted with the tour's password",
                ReadOnly => "it cannot be read without first recovering a log that an interrupted program left beside it",
                _ => $"it could not be read: {ex.Message}",
            };
            return false;
        }
    }

    /// <summary>The file beside a trace that holds the SHA-256 of the trace's bytes as the tour wrote them, in hex.</summary>
    public static string DigestPathOf(string tracePath) => tracePath + ".sha256";

    /// <summary>
    /// Whether the trace at <paramref name="tracePath"/> holds exactly the bytes the tour wrote: the digest file beside it
    /// names their SHA-256. An edited trace, or another file saved under its name, does not match. The trace is hashed as
    /// a stream, so a large file is never read into memory. Otherwise <paramref name="reason"/> says why not, without
    /// quoting the file.
    /// </summary>
    public static bool IsTourTrace(string tracePath, out string reason)
    {
        try
        {
            var recorded = File.ReadAllText(DigestPathOf(tracePath)).Trim();
            using var trace = File.OpenRead(tracePath);
            if (string.Equals(recorded, Convert.ToHexString(SHA256.HashData(trace)), StringComparison.OrdinalIgnoreCase))
            {
                reason = "";
                return true;
            }

            reason = "its bytes differ from the ones the tour wrote";
            return false;
        }
        catch (FileNotFoundException)
        {
            reason = "the tour holds no record of writing it";
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = "it could not be read";
            return false;
        }
    }

    /// <summary>
    /// Writes <paramref name="bytes"/> as the trace at <paramref name="tracePath"/> and never replaces a file there. The
    /// bytes go to a temporary file beside it and their digest to <see cref="DigestPathOf"/>; the temporary file is then
    /// moved to the trace's path, a move that fails when a file is already there. A run killed partway leaves no partial
    /// trace, only a temporary file.
    /// </summary>
    /// <exception cref="IOException">A file is at <paramref name="tracePath"/>, or a write failed.</exception>
    public static void WriteTrace(string tracePath, byte[] bytes)
    {
        var temporary = $"{tracePath}.{Guid.NewGuid():N}.partial";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.WriteAllText(DigestPathOf(tracePath), Convert.ToHexString(SHA256.HashData(bytes)));
            File.Move(temporary, tracePath, overwrite: false);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    // Opens the file read-only under the tour's cipher and password. A read-write open can already write (it rolls back
    // a journal or recovers a write-ahead log left beside the file), and these checks must never change a file they may
    // not own. (A read-only open of a database in WAL mode can still rebuild its shared-memory index, the -shm file
    // beside it; that file holds no data.)
    private static SqliteConnection OpenReadOnly(string path)
    {
        SQLitePCL.Batteries_V2.Init();
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();

            // SQLite3MultipleCiphers takes the cipher, then the key, before the first page is read: the same cipher and
            // password the tour writes with. Neither statement reads the file.
            command.CommandText = $"PRAGMA cipher = '{Cipher}'; PRAGMA key = '{Password}';";
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
