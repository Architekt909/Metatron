using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// ADR-0037 — <c>PRAGMA secure_delete=ON</c> on every connection, so freed pages are
/// zeroed rather than left in the freelist for forensic recovery. The concrete worry: crypto-shredding a
/// stream NULLs its wrapped per-stream key (ADR-0018), and without secure_delete the deleted wrapped-key
/// ciphertext lingers in a freed page where a raw read of the <c>.db</c> file could recover it — a GDPR-erasure
/// bypass. The attack tests read the wrapped-key bytes, shred the stream, then scan the whole raw database file and
/// assert those bytes are gone: once with only a checkpoint (secure_delete's own effect), and once through the
/// documented erasure recipe (shred, then reclaim).
/// </summary>
public sealed class SecureDeleteFreelistTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 16, 0, 0, 0, TimeSpan.Zero);

    private static EventData Note(string stream, string payload) =>
        new() { StreamId = stream, Kind = "secret.note", Payload = payload, SchemaVersion = 1 };

    private static bool FileContains(string path, byte[] needle)
    {
        // Read the whole file (test DBs are tiny) and search for the needle byte run. Share the handle
        // (ReadWrite|Delete) so a still-open SQLite connection elsewhere doesn't block the read on Windows.
        byte[] hay;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            hay = new byte[fs.Length];
            fs.ReadExactly(hay);
        }

        if (needle.Length == 0 || needle.Length > hay.Length)
            return false;
        return hay.AsSpan().IndexOf(needle) >= 0;
    }

    [Fact]
    public void Secure_delete_is_on_for_every_connection()
    {
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
        });

        // 1 = ON (zero freed pages). Pinned explicitly, not inherited from the bundle default.
        SqliteRaw.PragmaInt64(factory, "PRAGMA secure_delete;")
            .Should().Be(1, "freed pages must be zeroed so deleted key/payload ciphertext is not forensically recoverable");
    }

    [Fact]
    public void Shredding_zeroes_the_freed_wrapped_key_bytes_even_without_a_reclaim()
    {
        // secure_delete's own job, with no VACUUM to hide behind: the shred's UPDATE frees the space that held the
        // wrapped key inside its page, secure_delete overwrites that space with zeros, and a checkpoint writes the page
        // back to the .db file. Without secure_delete the old bytes would stay in the page's free space.
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true };
        var raw = new SqliteConnectionFactory(options);

        using var store = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new InMemoryKeyProvider());
        store.Append(Note("victim", """{"ssn":"123-45-6789"}"""));
        var wrappedKeyBytes = SqliteRaw.ReadWrappedKey(raw, "victim");
        SqliteRaw.Exec(raw, "PRAGMA wal_checkpoint(TRUNCATE);");
        FileContains(path.DbFile, wrappedKeyBytes)
            .Should().BeTrue("precondition: the wrapped key is stored in the unencrypted database file before shredding");

        store.Maintenance.ShredStreamKey("victim");
        SqliteRaw.Exec(raw, "PRAGMA wal_checkpoint(TRUNCATE);"); // the page with the freed space reaches the .db file

        // Checked on the key's leading bytes as well as the whole key: SQLite writes the row's new, shorter record into
        // the tail of the space it just freed, which overwrites the tail of the old key whatever secure_delete says, so
        // only the head of the old key tells a zeroed region from a merely freed one. 16 random bytes cannot occur
        // anywhere else in the file by chance.
        FileContains(path.DbFile, wrappedKeyBytes)
            .Should().BeFalse("the shredded wrapped key must not survive in the file");
        FileContains(path.DbFile, wrappedKeyBytes[..16])
            .Should().BeFalse("secure_delete zeroes the freed wrapped-key bytes, the head of the old key included");
    }

    [Fact]
    public void A_shredded_wrapped_key_is_not_recoverable_from_the_raw_database_file_after_the_erasure_recipe()
    {
        // The security END-STATE ADR-0037 cares about: after forgetting a stream, its wrapped per-stream key must
        // not be forensically recoverable from the .db file. NO page password (AllowUnencryptedAtRest) so the
        // wrapped-key BLOB is visible in the raw file — exactly the forensic surface. Payload encryption IS on
        // (payloadKeyProvider), so a wrapped per-stream key exists in stream_keys.
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true };

        byte[] wrappedKeyBytes;
        using (var store = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new InMemoryKeyProvider()))
        {
            store.Append(Note("victim", """{"ssn":"123-45-6789"}"""));

            // Capture the wrapped-key ciphertext that the shred will delete.
            wrappedKeyBytes = SqliteRaw.ReadWrappedKey(new SqliteConnectionFactory(options), "victim");
            wrappedKeyBytes.Should().NotBeEmpty();

            // Checkpoint so the fresh write lands in the main .db file (WAL writes live in -wal until then),
            // then sanity-check the wrapped key IS present in the raw .db BEFORE forgetting — otherwise the
            // after-assertion would be vacuously true.
            SqliteRaw.Exec(new SqliteConnectionFactory(options), "PRAGMA wal_checkpoint(TRUNCATE);");
            FileContains(path.DbFile, wrappedKeyBytes)
                .Should().BeTrue("the wrapped key is stored in the unencrypted database file before shredding");

            // Forget the stream (NULLs the wrapped key), then Reclaim() — VACUUM + wal_checkpoint(TRUNCATE),
            // the documented scrub for an erasure: VACUUM rewrites the file dropping the freelist, so the deleted
            // ciphertext is gone from the .db whatever secure_delete did (the test above proves secure_delete alone).
            // This is the recommended erasure recipe: shred, then reclaim — see the crypto-shredding spec / ADR-0037.
            store.Maintenance.ShredStreamKey("victim");
            store.Maintenance.Reclaim();
        }

        // THE FORENSIC READ: scan the whole raw database file. The deleted wrapped-key ciphertext must NOT be
        // recoverable.
        FileContains(path.DbFile, wrappedKeyBytes)
            .Should().BeFalse("the shredded wrapped-key ciphertext must not survive in the database file after shred + reclaim");
    }
}
