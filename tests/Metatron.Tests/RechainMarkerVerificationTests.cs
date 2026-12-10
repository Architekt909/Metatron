using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using static Metatron.Tests.RollingRewrite;

namespace Metatron.Tests;

/// <summary>
/// The re-chain marker a bounded rolling rewrite leaves between transactions (Metatron ADR-0086) fails closed: a forged,
/// stale, orphan or deleted marker, a prefix spliced below an authentic marker, or tampering on either side of the break
/// is a divergence; the rolling walk refuses to continue from a marker that no longer matches the log; and the
/// independent inspector CLI steps across an authentic break and rejects a forged one.
/// </summary>
public sealed class RechainMarkerVerificationTests
{
    [Theory]
    [InlineData("tamper below the break", 7)]
    [InlineData("tamper above the break", 14)]
    [InlineData("forge the marker's old hash", 10)]
    [InlineData("move the marker", 10)]
    [InlineData("delete the marker", 10)]
    [InlineData("marker MAC computed without the key", 10)]
    public void Tampering_on_either_side_of_a_break_or_with_the_marker_itself_is_a_divergence(string attack, long divergesAt)
    {
        using var db = new RollingRewriteDb(chainKey: new InMemoryKeyProvider());
        Seed(db.Store, 20);
        StopAfter(db.Store, [new(4, Shaped(4))], Rows(3), windows: 2);
        BreakSequence(db.Factory).Should().Be(10);
        ShouldVerify(db.Store, "precondition: the in-progress log verifies");

        switch (attack)
        {
            case "tamper below the break":
                SqliteRaw.Exec(db.Factory, "UPDATE events SET payload = '{\"n\":666}' WHERE sequence = 7;");
                break;
            case "tamper above the break":
                SqliteRaw.Exec(db.Factory, "UPDATE events SET payload = '{\"n\":666}' WHERE sequence = 14;");
                break;
            case "forge the marker's old hash":
                SqliteRaw.Exec(db.Factory, "UPDATE chain_rechain SET old_predecessor_hash = zeroblob(32) WHERE id = 1;");
                break;
            case "move the marker":
                SqliteRaw.Exec(db.Factory, "UPDATE chain_rechain SET break_sequence = 12 WHERE id = 1;");
                break;
            case "delete the marker":
                SqliteRaw.Exec(db.Factory, "DELETE FROM chain_rechain WHERE id = 1;");
                break;
            case "marker MAC computed without the key":
                ForgeUnkeyedMarker(db.Factory);
                break;
        }

        var report = db.Store.VerifyIntegrity();
        report.IsValid.Should().BeFalse(attack);
        // A tampered row diverges at itself; every marker attack diverges at the break (10), the first row that chains from
        // the old hash of its predecessor and so can only be crossed with an authentic marker.
        report.FirstDivergenceSequence.Should().Be(divergesAt);

        // The rolling walk refuses to re-bless a log whose marker no longer matches it (a deleted marker leaves nothing
        // to continue).
        if (attack is "forge the marker's old hash" or "move the marker" or "marker MAC computed without the key")
        {
            var act = () => db.Store.Maintenance.RewritePayloads([]);
            act.Should().Throw<InvalidOperationException>().WithMessage("*re-chain marker*");
            BreakSequence(db.Factory).Should().NotBeNull("the refused walk wrote nothing");
        }
    }

    // The unkeyed (SHA-256) MAC is computable by anyone; under a keyed chain it must never be accepted.
    private static void ForgeUnkeyedMarker(SqliteConnectionFactory factory)
    {
        using var connection = factory.Open();
        byte[] oldHash, newHash;
        long breakSequence;
        using (var read = connection.CreateCommand())
        {
            read.CommandText = "SELECT break_sequence, old_predecessor_hash, new_predecessor_hash FROM chain_rechain WHERE id = 1;";
            using var reader = read.ExecuteReader();
            reader.Read();
            breakSequence = reader.GetInt64(0);
            oldHash = reader.GetFieldValue<byte[]>(1);
            newHash = reader.GetFieldValue<byte[]>(2);
        }

        using var write = connection.CreateCommand();
        write.CommandText = "UPDATE chain_rechain SET marker = $marker WHERE id = 1;";
        write.Parameters.AddWithValue("$marker", ChainHash.ComputeRechainMarker(key: null, breakSequence, oldHash, newHash));
        write.ExecuteNonQuery();
    }

    [Fact]
    public void A_prefix_rewritten_and_re_hashed_below_an_authentic_marker_is_a_divergence()
    {
        // The splice the marker's NEW-predecessor binding exists for: the prefix is altered and re-hashed so it chains
        // perfectly on its own, and the untouched authentic marker still vouches for the suffix. Only checking that the
        // marker's recorded prefix hash equals the stored one exposes it. (Unkeyed, so the test can re-hash a row; under
        // a keyed chain the same move needs a previously-legitimate prefix, and the binding catches that identically.)
        using var db = new RollingRewriteDb();
        Seed(db.Store, 20);
        StopAfter(db.Store, [new(4, Shaped(4))], Rows(3), windows: 2);
        BreakSequence(db.Factory).Should().Be(10);

        using (var connection = db.Factory.Open())
        {
            byte[] predecessor;
            ChainFrame frame;
            using (var read = connection.CreateCommand())
            {
                read.CommandText =
                    """
                    SELECT (SELECT chain_hash FROM events WHERE sequence = 8), id, occurred_at, stream_id, kind, schema_version, payload_codec
                    FROM events WHERE sequence = 9;
                    """;
                using var reader = read.ExecuteReader();
                reader.Read();
                predecessor = reader.GetFieldValue<byte[]>(0);
                frame = new ChainFrame
                {
                    Sequence = 9,
                    Id = reader.GetString(1),
                    OccurredAtText = reader.GetString(2),
                    StreamId = reader.GetString(3),
                    Kind = reader.GetString(4),
                    SchemaVersion = reader.GetInt32(5),
                    PayloadCodec = reader.GetInt64(6),
                    StoredPayload = """{"n":666}"""u8.ToArray(),
                };
            }

            using var write = connection.CreateCommand();
            write.CommandText = "UPDATE events SET payload = '{\"n\":666}', chain_hash = $hash WHERE sequence = 9;";
            write.Parameters.AddWithValue("$hash", ChainHash.Compute(key: null, predecessor, frame));
            write.ExecuteNonQuery();
        }

        db.Store.VerifyIntegrity(toSequence: 9).IsValid.Should().BeTrue("precondition: the spliced prefix chains on its own");
        var report = db.Store.VerifyIntegrity();
        report.IsValid.Should().BeFalse("the marker's recorded prefix hash no longer matches the stored row below the break");
        report.FirstDivergenceSequence.Should().Be(10);
    }

    [Fact]
    public void An_orphan_marker_beyond_the_head_is_a_divergence()
    {
        using var db = new RollingRewriteDb(); // unkeyed: the forger CAN compute a valid MAC, so only the orphan check can catch it
        Seed(db.Store, 5);
        var head = db.Store.ChainHashAt(5)!;
        SqliteRaw.Exec(db.Factory, "INSERT INTO chain_rechain (id, break_sequence, old_predecessor_hash, new_predecessor_hash, marker) VALUES (1, 99, zeroblob(32), zeroblob(32), zeroblob(32));");
        using (var connection = db.Factory.Open())
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "UPDATE chain_rechain SET new_predecessor_hash = $h, marker = $m WHERE id = 1;";
            cmd.Parameters.AddWithValue("$h", head);
            cmd.Parameters.AddWithValue("$m", ChainHash.ComputeRechainMarker(null, 99, ChainHash.Genesis, head));
            cmd.ExecuteNonQuery();
        }

        var report = db.Store.VerifyIntegrity();
        report.IsValid.Should().BeFalse();
        report.Failure.Should().Contain("beyond the log head");

        // The walk agrees with the verifier: it refuses the orphan rather than silently "finishing" it.
        var act = () => db.Store.Maintenance.RewritePayloads([]);
        act.Should().Throw<InvalidOperationException>().WithMessage("*beyond the log head*");
        BreakSequence(db.Factory).Should().Be(99);
    }

    [Fact]
    public void The_inspector_cli_accepts_a_re_chain_in_progress_and_rejects_a_forged_marker()
    {
        const string password = "rolling-cli";
        using var db = new RollingRewriteDb(password: password);
        Seed(db.Store, 20);
        StopAfter(db.Store, [new(4, Shaped(4))], Rows(3), windows: 2);
        db.Store.Dispose();

        var (healthyExit, _, healthyErr) = RunTool("verify", db.DbFile, "--password", password);
        healthyExit.Should().Be(0, $"the independent verifier must step across an authentic break (stderr: {healthyErr})");

        SqliteRaw.Exec(db.Factory, "UPDATE chain_rechain SET old_predecessor_hash = zeroblob(32) WHERE id = 1;");
        var (forgedExit, _, forgedErr) = RunTool("verify", db.DbFile, "--password", password);
        forgedExit.Should().Be(3);
        forgedErr.Should().Contain("re-chain marker");
    }

    private static (int ExitCode, string Stdout, string Stderr) RunTool(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exit = Tool.Program.Run(args, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }
}
