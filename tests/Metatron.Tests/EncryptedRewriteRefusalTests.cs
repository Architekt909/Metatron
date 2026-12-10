using System.Text;
using Metatron.Maintenance;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// A payload rewrite on a store with no payload encryption has no data key. Over an encrypted event it would store the new
/// content in plaintext, out of reach of a later shred, so both rewrite paths refuse it. Each test names the unhappy case of
/// <c>docs/cases/refuse-plaintext-rewrite.md</c> it answers.
/// </summary>
public sealed class EncryptedRewriteRefusalTests
{
    private static readonly DateTimeOffset Origin = new(2026, 11, 9, 0, 0, 0, TimeSpan.Zero);
    private static readonly string Large = "\"" + new string('x', 4096) + "\"";

    private static EventData Note(string payload, string? keyScope = null) =>
        new() { StreamId = "s", Kind = "secret.note", Payload = payload, SchemaVersion = 1, KeyScope = keyScope };

    private static SqliteDatabaseOptions Options(string dbFile) =>
        new() { DataSource = dbFile, Pooling = false, AllowUnencryptedAtRest = true };

    private static SqliteEventStore Open(string dbFile, IKeyProvider? provider, IPayloadCodec? codec = null) =>
        new(new SqliteConnectionFactory(Options(dbFile)), new ManualClock(Origin), new GuidIdGenerator(),
            payloadCodec: codec, compressionMinBytes: 256, payloadKeyProvider: provider);

    // Every row of every table, as text, so a refusal can be shown to have changed nothing: payloads, codecs, chain hashes,
    // the anchor, the re-chain marker and the key table alike.
    private static string Dump(string dbFile)
    {
        using var connection = new SqliteConnectionFactory(Options(dbFile)).Open();
        var tables = new List<string>();
        using (var list = connection.CreateCommand())
        {
            // The name of every user table, in a stable order.
            list.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;";
            using var names = list.ExecuteReader();
            while (names.Read())
                tables.Add(names.GetString(0));
        }

        var dump = new StringBuilder();
        foreach (var table in tables)
        {
            using var rows = connection.CreateCommand();
            // The whole table, by rowid so that two dumps compare line for line. The name comes from sqlite_master above.
            rows.CommandText = $"SELECT * FROM \"{table}\" ORDER BY rowid;";
            using var reader = rows.ExecuteReader();
            while (reader.Read())
            {
                dump.Append(table).Append(':');
                for (var i = 0; i < reader.FieldCount; i++)
                    dump.Append(reader.GetValue(i) is byte[] blob ? Convert.ToHexString(blob) : reader.GetValue(i)).Append('|');
                dump.Append('\n');
            }
        }

        return dump.ToString();
    }

    private static void SetCodec(string dbFile, long sequence, long codec)
    {
        using var connection = new SqliteConnectionFactory(Options(dbFile)).Open();
        using var update = connection.CreateCommand();
        // Stamps one row with an older encrypted codec marker, which a current writer never produces. The refusal reads only
        // the marker, so the sealed bytes need not match it.
        update.CommandText = "UPDATE events SET payload_codec = $codec WHERE sequence = $sequence;";
        update.Parameters.AddWithValue("$codec", codec);
        update.Parameters.AddWithValue("$sequence", sequence);
        update.ExecuteNonQuery();
    }

    private static void ShouldRefuseBothPaths(string dbFile, long sequence, string replacement, IPayloadCodec? codec = null)
    {
        using var store = Open(dbFile, provider: null, codec);
        var before = Dump(dbFile);

        var single = () => store.Maintenance.RewritePayload(sequence, replacement);
        single.Should().Throw<InvalidOperationException>().WithMessage("*cannot be rewritten*payloadKeyProvider*");
        Dump(dbFile).Should().Be(before, "a refused single rewrite changes nothing");

        var bounded = () => store.Maintenance.RewritePayloads([new PayloadRewrite(sequence, replacement)]);
        bounded.Should().Throw<InvalidOperationException>().WithMessage("*cannot be rewritten*payloadKeyProvider*");
        Dump(dbFile).Should().Be(before, "a refused bounded rewrite changes nothing");
    }

    // C1
    [Theory]
    [InlineData(4L, false, null)]
    [InlineData(5L, true, null)]
    [InlineData(256L, false, "pii")]
    [InlineData(257L, true, "pii")]
    public void A_rewrite_of_an_encrypted_event_with_no_provider_is_refused_and_changes_nothing(long codec, bool large, string? label)
    {
        using var path = new TempDbPath();
        var provider = new InMemoryKeyProvider();
        var zstd = new ZstdPayloadCodec();
        using (var writer = Open(path.DbFile, provider, zstd))
            writer.Append(Note(large ? Large : "\"secret\"", label));

        SqliteRaw.ReadPayloadCodec(new SqliteConnectionFactory(Options(path.DbFile)), 1).Should().Be(codec);

        ShouldRefuseBothPaths(path.DbFile, 1, Large, zstd);

        using var reopened = Open(path.DbFile, provider, zstd);
        reopened.ReadFrom(0).Single().Payload.Should().Be(large ? Large : "\"secret\"");
        reopened.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    // C1: the two older markers, which no current writer produces.
    [Theory]
    [InlineData(2L)]
    [InlineData(3L)]
    public void A_rewrite_of_an_event_under_an_older_encrypted_marker_with_no_provider_is_refused(long codec)
    {
        using var path = new TempDbPath();
        using (var writer = Open(path.DbFile, new InMemoryKeyProvider()))
            writer.Append(Note("\"secret\""));
        SetCodec(path.DbFile, 1, codec);

        ShouldRefuseBothPaths(path.DbFile, 1, "\"replacement\"");
    }

    // C1: the row's key is already gone, but only a store with the provider can tell that, so the refusal still applies.
    [Fact]
    public void A_rewrite_of_a_shredded_event_with_no_provider_is_refused()
    {
        using var path = new TempDbPath();
        using (var writer = Open(path.DbFile, new InMemoryKeyProvider()))
        {
            writer.Append(Note("\"secret\""));
            writer.Maintenance.ShredStreamKey("s");
        }

        ShouldRefuseBothPaths(path.DbFile, 1, """{"redacted":true}""");
    }

    // C2
    [Fact]
    public void A_refusal_in_a_bounded_rewrite_keeps_earlier_windows_and_rolls_back_its_own()
    {
        using var path = new TempDbPath();
        var provider = new InMemoryKeyProvider();
        using (var plain = Open(path.DbFile, provider: null))
        {
            for (var i = 1; i <= 3; i++)
                plain.Append(Note($$"""{"plain":{{i}}}"""));
        }

        using (var writer = Open(path.DbFile, provider))
            writer.Append(Note("\"secret\""));

        using (var noProvider = Open(path.DbFile, provider: null))
        {
            var act = () => noProvider.Maintenance.RewritePayloads(
                [new(1, "\"one\""), new(2, "\"two\""), new(3, "\"three\""), new(4, "\"leak\"")],
                new PayloadRewriteOptions { MaxRowsPerTransaction = 2 });

            act.Should().Throw<InvalidOperationException>().WithMessage("*cannot be rewritten*payloadKeyProvider*");
        }

        SqliteRaw.ReadPayloadCodec(new SqliteConnectionFactory(Options(path.DbFile)), 4).Should().Be(4);
        using var reopened = Open(path.DbFile, provider);
        reopened.ReadFrom(0).Select(e => e.Payload).Should().Equal("\"one\"", "\"two\"", """{"plain":3}""", "\"secret\"");
        reopened.VerifyIntegrity().IsValid.Should().BeTrue("the refused window rolled back and the committed one left a valid log");
    }

    // C5: already right before this fix, and it must stay right.
    [Fact]
    public void A_store_with_no_provider_still_rewrites_plaintext_under_any_compression_marker()
    {
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(Options(path.DbFile));
        using var zstdStore = Open(path.DbFile, provider: null, new ZstdPayloadCodec());
        zstdStore.Append(Note("\"small\""));
        zstdStore.Append(Note(Large));
        SqliteRaw.ReadPayloadCodec(factory, 1).Should().Be(0);
        SqliteRaw.ReadPayloadCodec(factory, 2).Should().Be(1);

        zstdStore.Maintenance.RewritePayload(1, "\"small-new\"");
        zstdStore.Maintenance.RewritePayloads([new PayloadRewrite(2, "\"large-new\"")]);
        zstdStore.ReadFrom(0).Select(e => e.Payload).Should().Equal("\"small-new\"", "\"large-new\"");

        // A custom codec id (6 to 255) is compression, never encryption. The marker is set outside the store, so the
        // row's stored link no longer verifies and a rewrite would refuse it; RechainLog accepts the log as it stands.
        SetCodec(path.DbFile, 2, 99);
        zstdStore.Maintenance.RechainLog();
        zstdStore.Maintenance.RewritePayload(2, "\"custom-new\"");
        zstdStore.ReadFrom(0).Select(e => e.Payload).Should().Equal("\"small-new\"", "\"custom-new\"");
        zstdStore.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    // C6: already right before this fix, and it must stay right.
    [Fact]
    public void Encrypted_rows_that_are_not_targets_do_not_block_a_rewrite_or_a_rechain()
    {
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(Options(path.DbFile));
        var provider = new InMemoryKeyProvider();
        using (var plain = Open(path.DbFile, provider: null))
        {
            plain.Append(Note("\"one\""));
            plain.Append(Note("\"two\""));
        }

        using (var writer = Open(path.DbFile, provider))
            writer.Append(Note("\"secret\""));
        var sealedBefore = SqliteRaw.ReadPayloadBlob(factory, 3);

        using (var noProvider = Open(path.DbFile, provider: null))
        {
            noProvider.Maintenance.RewritePayload(1, "\"one-new\"");
            noProvider.Maintenance.RewritePayloads([new PayloadRewrite(2, "\"two-new\"")]);
            noProvider.Maintenance.RewritePayloads([]);
        }

        SqliteRaw.ReadPayloadBlob(factory, 3).Should().Equal(sealedBefore);
        using var reopened = Open(path.DbFile, provider);
        reopened.ReadFrom(0).Select(e => e.Payload).Should().Equal("\"one-new\"", "\"two-new\"", "\"secret\"");
        reopened.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    // C7
    [Fact]
    public void The_refusal_comes_before_the_replacement_is_compressed()
    {
        using var path = new TempDbPath();
        using (var writer = Open(path.DbFile, new InMemoryKeyProvider()))
            writer.Append(Note("\"secret\""));

        ShouldRefuseBothPaths(path.DbFile, 1, Large, new ExplodingCodec());
    }
}
