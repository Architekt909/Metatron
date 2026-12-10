using System.Security.Cryptography;
using SQLitePCL;

namespace Metatron.Sqlite;

/// <summary>
/// A 256-bit raw database key, owned so it can be zeroed (Metatron ADR-0102, following ADR-0038). It holds a private copy
/// of the consumer's key in a pinned array, so the garbage collector can never leave another copy behind on the heap,
/// and hands it to SQLite3MultipleCiphers only through the native keying calls (<c>sqlite3_key_v2</c>,
/// <c>sqlite3_rekey_v2</c>). The key never becomes a string: it is not hex, not Base64 and not part of a connection
/// string, a <c>PRAGMA</c> text or an exception message.
/// </summary>
internal sealed class RawDatabaseKey
{
    /// <summary>The only accepted length of a raw key: 256 bits, the ChaCha20-Poly1305 key size (ADR-0063).</summary>
    internal const int KeyBytes = 32;

    /// <summary>The length of the salt SQLite3MultipleCiphers keeps in the clear at the start of the file.</summary>
    internal const int CipherSaltBytes = 16;

    // SQLite3MultipleCiphers' raw-key framing, MEASURED against the pinned bundle (SQLite3MC.PCLRaw.bundle 2.3.3 / SQLite
    // 3.53.0; ADR-0102): the key argument of sqlite3_key_v2 and sqlite3_rekey_v2 is the four ASCII bytes "raw:" followed
    // by the 32 key bytes, binary, in place. The prefix is what skips the PBKDF2 derivation. Without it the same 32 bytes
    // would be a passphrase, and any 64-character hex string a passphrase too (SqliteDatabaseKey.GetExistingPassword),
    // so nothing without this exact framing is ever read as a raw key. NUL and high-bit bytes are safe because the call
    // takes a length; there is no text form to truncate or re-encode.
    private static ReadOnlySpan<byte> RawPrefix => "raw:"u8;

    // The framed key: "raw:" + the 32 key bytes. Pinned so a compacting GC cannot leave a stale copy on the heap.
    private readonly byte[] _framed;

    private volatile bool _zeroed;

    private RawDatabaseKey(ReadOnlySpan<byte> key)
    {
        _framed = GC.AllocateUninitializedArray<byte>(RawPrefix.Length + KeyBytes, pinned: true);
        RawPrefix.CopyTo(_framed);
        key.CopyTo(_framed.AsSpan(RawPrefix.Length));
    }

    /// <summary>
    /// Copies <paramref name="key"/> into a new owned key. <see cref="RequireValid"/> runs first at every entry point, so
    /// the length here is already known to be right.
    /// </summary>
    internal static RawDatabaseKey Copy(ReadOnlySpan<byte> key) => new(key);

    /// <summary>
    /// Refuses a raw key that is not exactly <see cref="KeyBytes"/> long, or one given together with a non-empty password.
    /// Called before any file is touched and any key provider is asked. The message names lengths only, never bytes.
    /// </summary>
    /// <exception cref="ArgumentException">The length is wrong, or a password was also supplied.</exception>
    internal static void RequireValid(ReadOnlyMemory<byte>? rawKey, string? password, string parameterName)
    {
        if (rawKey is not { } key)
            return;

        if (key.Length != KeyBytes)
        {
            throw new ArgumentException(
                $"RawKey must be exactly {KeyBytes} bytes (256 bits); {key.Length} bytes were supplied. A raw key is used "
                + "as the cipher key with no derivation, so a key of any other length is refused.",
                parameterName);
        }

        if (!string.IsNullOrEmpty(password))
        {
            throw new ArgumentException(
                "Supply either Password or RawKey, not both: a store has one file key, and silently preferring one would "
                + "open the file with a key the caller did not mean.",
                parameterName);
        }
    }

    /// <summary>Keys a just-opened connection, before any page is read. A wrong key is reported by the first page access, not here.</summary>
    /// <exception cref="InvalidOperationException">The connection refused the key call; the bundle is not an encrypting one.</exception>
    internal void ApplyTo(Microsoft.Data.Sqlite.SqliteConnection connection)
    {
        ThrowIfZeroed();

        // sqlite3_key_v2 sets the page cipher's key for the "main" schema. It reads no page, so it cannot report a wrong
        // key: SQLite3MultipleCiphers reports that as SQLITE_NOTADB at the first page access. A non-zero result here means
        // the keying call itself is unavailable.
        var result = raw.sqlite3_key_v2(connection.Handle!, utf8z.FromString("main"), _framed);
        if (result != raw.SQLITE_OK)
        {
            throw new InvalidOperationException(
                $"SQLite refused the raw key (result {result}): the loaded native library is not an encryption-capable "
                + "SQLite3MultipleCiphers build (reference SQLite3MC.PCLRaw.bundle, ADR-0063). Failing closed so nothing is "
                + "written unencrypted.");
        }
    }

    /// <summary>
    /// Re-encrypts every page of the open database under this key in one rollback-journal transaction
    /// (<c>sqlite3_rekey_v2</c>), keeping the file's key-derivation salt (<paramref name="salt"/>, ADR-0104). The caller has
    /// already switched the database to a rollback journal; rekeying refuses a WAL database. Returns SQLite's result code.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="salt"/> is not <see cref="CipherSaltBytes"/> long.</exception>
    internal int RekeyOpenDatabase(Microsoft.Data.Sqlite.SqliteConnection connection, ReadOnlySpan<byte> salt)
    {
        ThrowIfZeroed();
        if (salt.Length != CipherSaltBytes)
            throw new ArgumentException($"The cipher salt must be exactly {CipherSaltBytes} bytes; {salt.Length} were supplied.", nameof(salt));

        // The rekey framing is "raw:", the 32 key bytes, then the 16 salt bytes. With the salt given, SQLite3MultipleCiphers
        // writes that salt to page 1 instead of a new random one (MEASURED: ADR-0104). A password-keyed file's old key is
        // derived from those bytes, so keeping them keeps the old key derivable until the commit: a crash before it rolls
        // back under the old key. The array is pinned and zeroed for the same reason as _framed.
        var framedWithSalt = GC.AllocateUninitializedArray<byte>(_framed.Length + CipherSaltBytes, pinned: true);
        try
        {
            _framed.CopyTo(framedWithSalt, 0);
            salt.CopyTo(framedWithSalt.AsSpan(_framed.Length));

            // sqlite3_rekey_v2 re-encrypts every page of the "main" schema inside a single write transaction: pages go out
            // under the new key while the rollback journal keeps the old-key images, so a crash rolls back to a complete
            // old-key file (MEASURED: ADR-0102, ADR-0104). The cipher stays the one the connection was opened with.
            return raw.sqlite3_rekey_v2(connection.Handle!, utf8z.FromString("main"), framedWithSalt);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(framedWithSalt);
        }
    }

    /// <summary>Overwrites the owned copy with zeros (ADR-0038). Idempotent. A later use throws <see cref="ObjectDisposedException"/>.</summary>
    internal void Zero()
    {
        _zeroed = true;
        CryptographicOperations.ZeroMemory(_framed);
    }

    internal void ThrowIfZeroed()
    {
        if (_zeroed)
        {
            throw new ObjectDisposedException(
                nameof(RawDatabaseKey),
                "This raw key was zeroed when the store built on its factory closed (or failed to open), or when ZeroRawKey "
                + "was called. Build a new SqliteConnectionFactory from the options to open the log again.");
        }
    }
}
