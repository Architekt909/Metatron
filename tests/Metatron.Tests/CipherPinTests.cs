using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Metatron;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Microsoft.Data.Sqlite;

namespace Metatron.Tests;

/// <summary>
/// ADR-0063 — the at-rest cipher is PINNED to ChaCha20 explicitly (not inherited from the bundle default), the
/// pin engages on a real keyed connection, memory_security scrubbing is on, and a database encrypted by the
/// OLD, deprecated <c>SQLitePCLRaw.bundle_e_sqlite3mc</c> 2.1.11 bundle still opens and round-trips under the
/// new maintained <c>SQLite3MC.PCLRaw.bundle</c> 2.3.3 (cross-bundle cipher compatibility). These enter through
/// the real <see cref="SqliteConnectionFactory"/> / <see cref="SqliteEventStore"/> surface a consumer hits.
/// </summary>
public sealed class CipherPinTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 18, 12, 0, 0, TimeSpan.Zero);

    private static EventData Note(int n) => new()
    {
        StreamId = "s",
        Kind = "k.v1",
        Payload = $$"""{"n":{{n}}}""",
        SchemaVersion = 1,
    };

    [Fact]
    public void Cipher_is_pinned_to_chacha20_and_the_file_header_is_not_plaintext()
    {
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Password = "pinned-cipher-pw",
            Pooling = false,
        });

        // Materialize page 1 (migrations + an append) through the store, then assert the pin on a fresh open.
        using (var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator()))
            store.Append(Note(1));

        using (var conn = factory.Open())
        {
            // ChaCha20 is also the bundle's own default, so PRAGMA cipher alone cannot tell a pinned connection from an
            // unpinned one. The pin is the ?cipher=chacha20 parameter on the data source the connection was opened with.
            new SqliteConnectionStringBuilder(conn.ConnectionString).DataSource
                .Should().StartWith("file:").And.EndWith("?cipher=chacha20", "ADR-0063 pins the at-rest cipher on every keyed open");
        }

        SqliteRaw.PragmaText(factory, "PRAGMA cipher;").Should().Be("chacha20");

        // The file header proves the key actually ENGAGED: a plaintext DB starts with "SQLite format 3\0";
        // an encrypted one's page 1 is ciphertext. (PRAGMA cipher alone can't prove engagement — it reports
        // the configured name even unkeyed — so the two assertions together cover pin AND engagement.)
        Span<byte> header = stackalloc byte[16];
        using (var fs = new FileStream(path.DbFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            fs.ReadExactly(header);
        }

        Encoding.ASCII.GetString(header).Should().NotStartWith("SQLite format 3", "an encrypted file's page 1 is ciphertext");
    }

    [Fact]
    public void A_keyed_store_round_trips_with_the_factorys_scrubbing_pragma_in_force()
    {
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Password = "scrubbed-pw",
            Pooling = false,
        });

        // The factory issues `PRAGMA memory_security=1` on every open (ADR-0063, complements ADR-0038), so this keyed
        // store opens, appends and reads back with the pragma in force. SQLite3MC 2.3.3 exposes no readable signal for
        // the setting (the read pragma returns no row, and it is not a sqlite3mc_config key), so the scrubbing itself, a
        // heap-internal effect, is not observable: this proves only that the pragma does not break a keyed store.
        using (var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator()))
        {
            store.Append(Note(1));
            store.Append(Note(2));
        }

        using var reopened = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        reopened.ReadFrom(0).Select(e => e.Payload).Should().Equal("""{"n":1}""", """{"n":2}""");
    }

    // The cipher pin rewrites the data source into a SQLite filename URI; a file name with a space, a C1 control
    // character or another URI-significant character must be escaped so it cannot break out of the path into the
    // ?cipher query, and so SQLite decodes it back to the same name. A wrong encoding would still round-trip (the reopen
    // goes through the same URI), so the test also checks where the file landed. U+0085 is two UTF-8 bytes, which is
    // how SQLite decodes the path; escaped as its code point it was one byte, and named another file.
    [Theory]
    [InlineData("ledger with spaces.db")]
    [InlineData("c1\u0085control.db")]
    public void An_encrypted_store_whose_file_name_needs_escaping_round_trips_at_that_name(string fileName) =>
        ShouldRoundTripAt(fileName);

    [SkippableFact]
    public void An_encrypted_store_whose_file_name_holds_a_backslash_round_trips_at_that_name()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows reads a backslash as a separator, so no file name can hold one.");

        // On Linux and macOS a backslash is an ordinary character of a file name. Turned into "/", it named a file in a
        // folder "back" beside the database, a different path.
        ShouldRoundTripAt(@"back\slash.db");
    }

    private static void ShouldRoundTripAt(string fileName)
    {
        using var dir = new TempDirectory("metatron pin ", create: true);
        var dbFile = Path.Combine(dir.Path, fileName);
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = dbFile,
            Password = "spacey-pw",
            Pooling = false,
        });

        using (var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator()))
        {
            store.Append(Note(1));
            store.Append(Note(2));
        }

        using (var reopened = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator()))
            reopened.ReadFrom(0).Select(e => e.Payload).Should().Equal("""{"n":1}""", """{"n":2}""");

        SqliteRaw.PragmaText(factory, "PRAGMA cipher;").Should().Be("chacha20");

        File.Exists(dbFile).Should().BeTrue("the database is created at the configured path, not at a percent-encoded name");
        Directory.EnumerateFiles(dir.Path).Select(Path.GetFileName)
            .Should().BeSubsetOf([fileName, fileName + "-wal", fileName + "-shm"], "only the database and its sidecars are written");
    }

    // Paths without a backslash: the URI is the same on every operating system.
    [Theory]
    [InlineData("/var/lib/metatron.db", "file:/var/lib/metatron.db?cipher=chacha20")]
    [InlineData("/var/lib/my data.db", "file:/var/lib/my%20data.db?cipher=chacha20")]
    [InlineData("/var/lib/100%.db", "file:/var/lib/100%25.db?cipher=chacha20")]
    [InlineData("/var/lib/what?.db", "file:/var/lib/what%3F.db?cipher=chacha20")]
    [InlineData("/var/lib/no#1.db", "file:/var/lib/no%231.db?cipher=chacha20")]
    [InlineData("/var/lib/tab\there.db", "file:/var/lib/tab%09here.db?cipher=chacha20")]
    [InlineData("/var/lib/c1\u0085.db", "file:/var/lib/c1%C2%85.db?cipher=chacha20")] // U+0085 as its two UTF-8 bytes
    [InlineData("/var/lib/données/日本.db", "file:/var/lib/données/日本.db?cipher=chacha20")]
    [InlineData("data/ledger.db", "file:data/ledger.db?cipher=chacha20")]
    // ADR-0096: a path whose encoded form starts with "//" goes after an EMPTY authority. Without it, SQLite reads the
    // first folder as the URI authority and refuses the open.
    [InlineData("//var/lib/metatron.db", "file:////var/lib/metatron.db?cipher=chacha20")]
    public void KeyedDataSource_builds_a_cipher_pinned_uri(string rawPath, string expected) =>
        SqliteCipherPin.DataSource(rawPath, keyed: true).Should().Be(expected);

    // Windows paths: a backslash is a separator and becomes "/".
    [SkippableTheory]
    [Trait("Platform", "Windows")]
    [InlineData(@"C:\data\ledger.db", "file:C:/data/ledger.db?cipher=chacha20")]
    [InlineData(@"C:\my data\ledger.db", "file:C:/my%20data/ledger.db?cipher=chacha20")]
    [InlineData(@"C:\100%\ledger.db", "file:C:/100%25/ledger.db?cipher=chacha20")]
    [InlineData(@"data\ledger.db", "file:data/ledger.db?cipher=chacha20")]
    [InlineData(@"C:\données\日本\ledger.db", "file:C:/données/日本/ledger.db?cipher=chacha20")]
    [InlineData(@"C:\a b\100% #1?.db", "file:C:/a%20b/100%25%20%231%3F.db?cipher=chacha20")]
    // ADR-0096: a path whose encoded form starts with "//" goes after an EMPTY authority. Without it, SQLite reads the
    // server name (or the "?" of a device path) as the URI authority and refuses the open.
    [InlineData(@"\\server\share\ledger.db", "file:////server/share/ledger.db?cipher=chacha20")]
    [InlineData(@"\\server\share\my data\#1.db", "file:////server/share/my%20data/%231.db?cipher=chacha20")]
    [InlineData(@"\\?\C:\data\ledger.db", "file:////%3F/C:/data/ledger.db?cipher=chacha20")]
    [InlineData(@"\\?\UNC\server\share\ledger.db", "file:////%3F/UNC/server/share/ledger.db?cipher=chacha20")]
    [InlineData(@"\\.\C:\data\ledger.db", "file:////./C:/data/ledger.db?cipher=chacha20")]
    public void On_windows_a_keyed_data_source_uri_turns_a_backslash_into_a_slash(string rawPath, string expected)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "A backslash is a separator only on Windows.");
        SqliteCipherPin.DataSource(rawPath, keyed: true).Should().Be(expected);
    }

    [SkippableFact]
    public void Elsewhere_a_keyed_data_source_uri_keeps_a_backslash_as_part_of_the_name()
    {
        Skip.If(OperatingSystem.IsWindows(), "A backslash is a separator on Windows.");
        SqliteCipherPin.DataSource(@"/var/lib/back\slash.db", keyed: true).Should().Be(@"file:/var/lib/back\slash.db?cipher=chacha20");
    }

    [Fact]
    public void Unkeyed_and_in_memory_data_sources_are_left_raw()
    {
        // An unencrypted store has no cipher to pin; an in-memory store has no page encryption — both keep the
        // raw data source so the encrypted-at-rest guard and file reads see the real path, not a URI.
        SqliteCipherPin.DataSource(@"C:\data\plain.db", keyed: false).Should().Be(@"C:\data\plain.db");
        SqliteCipherPin.DataSource(":memory:", keyed: true).Should().Be(":memory:");
        SqliteCipherPin.DataSource("file::memory:", keyed: true).Should().Be("file::memory:");
    }

    [Fact]
    public void An_existing_file_uri_data_source_is_not_rewrapped()
    {
        // A consumer may already pass a SQLite filename URI; append the cipher param rather than nesting file:.
        SqliteCipherPin.DataSource("file:/var/lib/metatron.db", keyed: true)
            .Should().Be("file:/var/lib/metatron.db?cipher=chacha20");
        SqliteCipherPin.DataSource("file:/var/lib/metatron.db?mode=rwc", keyed: true)
            .Should().Be("file:/var/lib/metatron.db?mode=rwc&cipher=chacha20");
        SqliteCipherPin.DataSource("FILE:/var/lib/metatron.db", keyed: true)
            .Should().Be("file:FILE:/var/lib/metatron.db?cipher=chacha20",
                "SQLite reads only the lower-case scheme as a URI (FileNamedDataSource.IsSqliteUri), so FILE: starts a path");
    }

    [Fact]
    public void A_database_encrypted_by_the_old_2_1_11_bundle_opens_and_round_trips_under_the_new_bundle()
    {
        // ADR-0063 CIPHER-COMPAT GATE: Fixtures/LegacyDatabases/legacy-chacha20-2.1.11.db was minted by the
        // OLD, now-deprecated SQLitePCLRaw.bundle_e_sqlite3mc 2.1.11 (3 events on stream "compat", kind
        // "compat.note.v1", payloads {"n":1..3}; ChaCha20 by the old bundle default) and committed verbatim.
        // Opening it under the new SQLite3MC.PCLRaw.bundle 2.3.3 with the cipher pinned must decrypt and
        // round-trip it — proving the on-disk ChaCha20 format is compatible across the bundle migration.
        const string fixtureName = "legacy-chacha20-2.1.11.db";
        const string fixturePassword = "legacy-compat-passphrase-2.1.11";

        var fixture = Path.Combine(Path.GetDirectoryName(CallerFile())!, "Fixtures", "LegacyDatabases", fixtureName);
        File.Exists(fixture).Should().BeTrue($"the genuine old-bundle fixture {fixtureName} must be committed");

        using var temp = new TempDbPath();
        File.Copy(fixture, temp.DbFile, overwrite: true);

        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = temp.DbFile,
            Password = fixturePassword,
            Pooling = false,
        });

        // (a) The raw, un-migrated decrypt works: the old-bundle ciphertext reads under the new bundle + pin.
        SqliteRaw.PragmaText(factory, "PRAGMA cipher;").Should().Be("chacha20");
        using (var conn = factory.Open())
        {
            using var cnt = conn.CreateCommand();
            cnt.CommandText = "SELECT COUNT(*) FROM events;";
            Convert.ToInt64(cnt.ExecuteScalar(), CultureInfo.InvariantCulture).Should().Be(3);
        }

        // (b) The full consumer surface works on the legacy-encrypted file: open the store and read the events.
        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        var events = store.ReadFrom(0);
        events.Select(e => e.Kind).Should().AllBe("compat.note.v1");
        events.Select(e => e.Payload).Should().Equal("""{"n":1}""", """{"n":2}""", """{"n":3}""");
    }

    private static string CallerFile([CallerFilePath] string f = "") => f;
}
