using System.Text;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Metatron.Tool;
using static Metatron.Tests.Fakes.InspectorCli;

namespace Metatron.Tests;

/// <summary>
/// The `metatron verify` verb (ADR-0016, ADR-0025, ADR-0052) against damaged or tampered databases, driven
/// in-process through the CLI entry point: an integrity failure always exits with VerifyProblems and the problems
/// printed; with a chain key given, so does every chain or anchor mismatch, because a forger without the key can make
/// a changed log look like a key problem; only a keyed chain checked with no key at all exits with ChainKeyNeeded; and
/// only a mistake in the command line itself is a usage error.
/// </summary>
public sealed class ToolVerifyTests
{
    [Fact]
    public void A_malformed_head_hash_is_reported_as_tampering()
    {
        const string password = "cli-malformed-head";
        using var path = new TempDbPath();
        var factory = SeedStore(path.DbFile, 3, password);

        // A different tool overwrites the head row's chain hash with bytes that are not a 32-byte digest at all.
        SqliteRaw.WriteChainHash(factory, sequence: 3, [0x01, 0x02, 0x03, 0x04, 0x05]);

        var (headExit, _, headErr) = Run("verify", path.DbFile, "--password", password, "--head");
        headExit.Should().Be(ExitCode.VerifyProblems, "a damaged head row is an integrity failure, not a mistake in the command line");
        headErr.Should().Contain("verify --head: FAIL").And.Contain("chain hash");

        var (fullExit, _, fullErr) = Run("verify", path.DbFile, "--password", password);
        fullExit.Should().Be(ExitCode.VerifyProblems, "a damaged head row is an integrity failure, not a mistake in the command line");
        fullErr.Should().Contain("chain hash mismatch at sequence 3", "full verify must print the problems its chain walk found");
    }

    [Fact]
    public void A_chain_key_variable_holding_invalid_hex_is_a_usage_error_naming_the_variable()
    {
        const string password = "cli-bad-key-hex";
        using var path = new TempDbPath();
        SeedStore(path.DbFile, 1, password);
        using var variable = new UniqueEnvironmentVariable("not-hex");

        var (exit, _, stderr) = Run("verify", path.DbFile, "--password", password, "--chain-key-env", variable.Name);
        exit.Should().Be(ExitCode.UsageError, "a malformed key in the named variable is a mistake in how the tool was invoked");
        stderr.Should().Contain(variable.Name);
    }

    [Fact]
    public void A_log_written_before_the_hash_chain_existed_gets_the_legacy_verdict_not_a_sql_error()
    {
        const string password = "cli-pre-chain-schema";
        using var path = new TempDbPath();
        var factory = SeedStore(path.DbFile, 3, password);

        RewindToPreChainSchema(factory);

        var (exit, _, stderr) = Run("verify", path.DbFile, "--password", password);
        exit.Should().Be(ExitCode.ChainAbsent, "a log with no chain_hash column cannot be verified cryptographically; stderr was: {0}", stderr);
        stderr.Should().ContainEquivalentOf("no tamper-evident hash chain");

        (exit, var stdout, stderr) = Run("verify", path.DbFile, "--password", password, "--allow-legacy");
        exit.Should().Be(ExitCode.Ok, "--allow-legacy inspects a known-legacy log; stderr was: {0}", stderr);
        stdout.Should().Contain("hash chain: not present").And.Contain("OK (structural)");

        // A chain key changes nothing for a log with no anchor table: there is no anchor to weigh the key against.
        using (var chainKey = new UniqueEnvironmentVariable(Convert.ToHexString(new InMemoryKeyProvider().GetOrCreateKey(SqliteEventStore.ChainKeyName))))
        {
            (exit, _, stderr) = Run("verify", path.DbFile, "--password", password, "--chain-key-env", chainKey.Name);
            exit.Should().Be(ExitCode.ChainAbsent, "stderr was: {0}", stderr);
        }

        (exit, _, stderr) = Run("verify", path.DbFile, "--password", password, "--head");
        exit.Should().Be(ExitCode.VerifyProblems, "a non-empty log with no head anchor fails the head check; stderr was: {0}", stderr);
        stderr.Should().Contain("Head anchor missing on a non-empty log (head sequence 3)").And.Contain("RechainLog");

        // An emptied pre-chain log is vacuously intact, exactly as an empty modern log is.
        SqliteRaw.Exec(factory, "DELETE FROM events;");
        (exit, stdout, stderr) = Run("verify", path.DbFile, "--password", password);
        exit.Should().Be(ExitCode.Ok, "an empty log has nothing to verify; stderr was: {0}", stderr);
        stdout.Should().Contain("empty log");
    }

    [Fact]
    public void Verify_head_on_a_log_older_than_the_anchor_names_RechainLog_not_an_anchor_removed_out_of_band()
    {
        // Written by Metatron 0.21.2: a whole chain, but no chain_head table, because the anchor did not exist yet. The
        // file alone cannot tell that from an anchor table dropped outside the store, so the failure names both causes
        // and the one act that anchors the log as it stands.
        using var db = CopyOfLegacyFixture("legacy-unkeyed-66.db");

        var (exit, stdout, stderr) = Run("verify", db.DbFile, "--head");

        exit.Should().Be(ExitCode.VerifyProblems, "without an anchor the head check cannot pass, whatever the cause");
        stdout.Should().NotContain("removed out of band", "nothing says the anchor of a log written before the anchor existed was removed");
        stderr.Should().Contain("Head anchor missing on a non-empty log (head sequence 66)").And.Contain("RechainLog");
        stderr.Should().NotContain("removed out of band").And.NotContain("not applicable",
            "a failed check that also says it does not apply contradicts itself");
    }

    [Fact]
    public void Verify_of_a_keyed_chain_without_the_key_says_the_chain_was_not_checked_and_fails_only_the_missing_anchor()
    {
        // Written by Metatron 0.21.2 with an HMAC chain under InMemoryKeyProvider's deterministic "metatron-chain" key,
        // and before the head anchor existed, so the chain's links are the only evidence of its key. The missing anchor
        // over its chained head is a problem with or without the key; the links are checked only with it.
        using var db = CopyOfLegacyFixture("legacy-keyed-66.db");

        var (exit, stdout, stderr) = Run("verify", db.DbFile);
        exit.Should().Be(ExitCode.VerifyProblems, "a chained log with no head anchor fails, whatever the key; stderr was: {0}", stderr);
        stderr.Should().Contain("verify: FAIL: Head anchor missing on a non-empty log (head sequence 66)").And.Contain("RechainLog");
        stderr.Should().Contain("the hash chain was not checked").And.Contain("keyed").And.Contain("--chain-key-env");
        stderr.Should().NotContain("mismatch", "no link was found wrong; no link could be checked");
        stdout.Should().Contain("hash chain: keyed").And.NotContain("verify: OK").And.NotContain("0 chained row(s)",
            "the log has a chain; it could not be checked");

        using var chainKey = new UniqueEnvironmentVariable(Convert.ToHexString(new InMemoryKeyProvider().GetOrCreateKey(SqliteEventStore.ChainKeyName)));
        (exit, stdout, stderr) = Run("verify", db.DbFile, "--chain-key-env", chainKey.Name);
        exit.Should().Be(ExitCode.VerifyProblems, "the key checks every link, and the anchor is still missing; stderr was: {0}", stderr);
        stdout.Should().Contain("66 chained row(s)");
        stderr.Should().Contain("Head anchor missing on a non-empty log (head sequence 66)").And.NotContain("mismatch");
    }

    [Fact]
    [Trait("Category", "Release")] // 10 s on the Mac, suite of 2026-11-09
    public void A_key_nothing_recomputes_under_is_a_failed_check_that_names_both_causes_and_never_says_to_drop_the_key()
    {
        // The accepted cost of the safe rule: an intact chain checked with a key that is not the writer's reads as a
        // failed check, because a forger without the key can make a changed log look exactly like that (see the
        // forgery tests below). The message leads with the safe reading and says how to settle it.
        using var keyed = new TempDbPath();
        SeedStore(keyed.DbFile, 3, chainKeyProvider: new InMemoryKeyProvider());
        using var unkeyed = new TempDbPath();
        SeedStore(unkeyed.DbFile, 3);
        using var wrongKey = new UniqueEnvironmentVariable(new string('A', 2 * ChainHash.Length));

        foreach (var database in new[] { keyed.DbFile, unkeyed.DbFile })
        {
            foreach (var head in new[] { false, true })
            {
                string[] options = head ? ["--chain-key-env", wrongKey.Name, "--head"] : ["--chain-key-env", wrongKey.Name];

                var (exit, stdout, stderr) = Run(["verify", database, .. options]);

                exit.Should().Be(ExitCode.VerifyProblems,
                    "with a key given, a chain that does not recompute under it is a failed check (head check: {0}); stderr was: {1}", head, stderr);
                stderr.Should().Contain("FAIL").And.Contain(BothCauses);
                ShouldNotSteerAwayFromTheKey(stdout + stderr);
            }
        }
    }

    [Fact]
    public void A_keyless_unkeyed_rewrite_of_a_keyed_log_checked_with_the_real_key_is_a_failed_check_not_a_key_problem()
    {
        // The attacker a keyed chain exists to stop: no key, but write access and the public ChainHash. They change a
        // payload and recompute every link and the head anchor unkeyed. A key holder who verifies with the real key must
        // be told the check failed, never that the chain "is unkeyed" and should be checked without the key, which
        // passes the forgery.
        var keyProvider = new InMemoryKeyProvider();
        using var path = new TempDbPath();
        var factory = SeedStore(path.DbFile, 4, chainKeyProvider: keyProvider);
        using var chainKey = new UniqueEnvironmentVariable(Convert.ToHexString(keyProvider.GetOrCreateKey(SqliteEventStore.ChainKeyName)));
        SqliteRaw.Exec(factory, """UPDATE events SET payload = '{"n":999999}' WHERE sequence = 2;""");
        RechainUnkeyedFrom(factory, fromSequence: 1);

        var (exit, stdout, stderr) = Run("verify", path.DbFile, "--chain-key-env", chainKey.Name);

        exit.Should().Be(ExitCode.VerifyProblems, "stdout was: {0}; stderr was: {1}", stdout, stderr);
        stderr.Should().Contain("chain hash mismatch at sequence 1").And.Contain("first divergence at sequence 1").And.Contain(BothCauses);
        ShouldNotSteerAwayFromTheKey(stdout + stderr);
    }

    [Fact]
    public void A_keyless_forgery_of_the_head_checked_with_the_real_key_is_a_failed_head_check()
    {
        // The cheaper forgery: rewrite only the head row's link unkeyed, append a forged row chained unkeyed after it,
        // and write an unkeyed anchor naming it. The O(1) head check weighs exactly those links and that anchor.
        var keyProvider = new InMemoryKeyProvider();
        using var path = new TempDbPath();
        var factory = SeedStore(path.DbFile, 4, chainKeyProvider: keyProvider);
        using var chainKey = new UniqueEnvironmentVariable(Convert.ToHexString(keyProvider.GetOrCreateKey(SqliteEventStore.ChainKeyName)));
        SqliteRaw.Exec(factory,
            """
            INSERT INTO events (sequence, id, occurred_at, stream_id, kind, payload, schema_version, payload_codec)
            SELECT 5, 'forged-5', occurred_at, stream_id, kind, '{"n":"forged"}', schema_version, payload_codec FROM events WHERE sequence = 4;
            """);
        RechainUnkeyedFrom(factory, fromSequence: 4);

        var (exit, stdout, stderr) = Run("verify", path.DbFile, "--chain-key-env", chainKey.Name, "--head");

        exit.Should().Be(ExitCode.VerifyProblems, "stdout was: {0}; stderr was: {1}", stdout, stderr);
        stdout.Should().Contain("head sequence 5").And.Contain("FAIL");
        stderr.Should().Contain("head anchor mismatch at sequence 5").And.Contain(BothCauses);
        ShouldNotSteerAwayFromTheKey(stdout + stderr);
    }

    [Theory]
    [InlineData("payload")]
    [InlineData("chain_hash")]
    public void A_keyed_chain_damaged_at_its_first_row_is_a_failed_check_under_the_right_key(string damaged)
    {
        // Only the first row is damaged, so the key is proved by the links after it, and the mismatch is plain damage.
        var keyProvider = new InMemoryKeyProvider();
        using var path = new TempDbPath();
        var factory = SeedStore(path.DbFile, 4, chainKeyProvider: keyProvider);
        using var chainKey = new UniqueEnvironmentVariable(Convert.ToHexString(keyProvider.GetOrCreateKey(SqliteEventStore.ChainKeyName)));
        if (damaged == "payload")
            SqliteRaw.Exec(factory, """UPDATE events SET payload = '{"n":99}' WHERE sequence = 1;""");
        else
            SqliteRaw.WriteChainHash(factory, sequence: 1, new byte[ChainHash.Length]);

        var (exit, stdout, stderr) = Run("verify", path.DbFile, "--chain-key-env", chainKey.Name);

        exit.Should().Be(ExitCode.VerifyProblems, "stdout was: {0}; stderr was: {1}", stdout, stderr);
        stderr.Should().Contain("chain hash mismatch at sequence 1").And.Contain("first divergence at sequence 1")
            .And.NotContain(BothCauses, "the later links recompute under the key, so the key is the writer's");
        ShouldNotSteerAwayFromTheKey(stdout + stderr);
    }

    [Theory]
    [InlineData("head row")]
    [InlineData("anchor")]
    public void A_keyed_head_rewritten_under_an_unmoved_sequence_is_a_failed_head_check_under_the_right_key(string rewritten)
    {
        var keyProvider = new InMemoryKeyProvider();
        using var path = new TempDbPath();
        var factory = SeedStore(path.DbFile, 4, chainKeyProvider: keyProvider);
        using var chainKey = new UniqueEnvironmentVariable(Convert.ToHexString(keyProvider.GetOrCreateKey(SqliteEventStore.ChainKeyName)));
        if (rewritten == "head row")
            SqliteRaw.WriteChainHash(factory, sequence: 4, new byte[ChainHash.Length]);
        else
            SqliteRaw.WriteHeadAnchorBlob(factory, new byte[ChainHash.Length]);

        var (headExit, headOut, headErr) = Run("verify", path.DbFile, "--chain-key-env", chainKey.Name, "--head");
        var (fullExit, fullOut, fullErr) = Run("verify", path.DbFile, "--chain-key-env", chainKey.Name);

        headExit.Should().Be(ExitCode.VerifyProblems, "stdout was: {0}; stderr was: {1}", headOut, headErr);
        headErr.Should().Contain("head anchor mismatch at sequence 4");
        fullExit.Should().Be(ExitCode.VerifyProblems, "stdout was: {0}; stderr was: {1}", fullOut, fullErr);
        fullErr.Should().Contain("first divergence at sequence 4");
        foreach (var output in new[] { headOut + headErr, fullOut + fullErr })
        {
            output.Should().NotContain(BothCauses, "the link below the head recomputes under the key, so the key is the writer's");
            ShouldNotSteerAwayFromTheKey(output);
        }
    }

    [Fact]
    public void A_keyed_log_whose_chain_hashes_were_stripped_is_a_failed_check_under_the_real_key()
    {
        // A forger without the key strips every chain hash and leaves the anchor, which no longer recomputes over the
        // head. Checked with the real key, that is a failed check: the chain-absent verdict would advise --allow-legacy,
        // and that check passes the forgery. Every row of a keyed log carries a chain hash, so the walk fails at the
        // first row, and the anchor fails at the head.
        var keyProvider = new InMemoryKeyProvider();
        using var path = new TempDbPath();
        var factory = SeedStore(path.DbFile, 3, chainKeyProvider: keyProvider);
        SqliteRaw.Exec(factory, "UPDATE events SET chain_hash = NULL;");
        using var chainKey = new UniqueEnvironmentVariable(Convert.ToHexString(keyProvider.GetOrCreateKey(SqliteEventStore.ChainKeyName)));

        foreach (var options in new[] { new[] { "--chain-key-env", chainKey.Name }, ["--chain-key-env", chainKey.Name, "--allow-legacy"] })
        {
            var (exit, stdout, stderr) = Run(["verify", path.DbFile, .. options]);

            exit.Should().Be(ExitCode.VerifyProblems, "{0}; stdout was: {1}; stderr was: {2}", string.Join(' ', options), stdout, stderr);
            stderr.Should().Contain("Row 1 has no chain hash").And.Contain("head anchor mismatch at sequence 3")
                .And.Contain("first divergence at sequence 1").And.Contain(BothCauses);
            (stdout + stderr).Should().NotContain("allow-legacy", "a check under the key must not be steered to one that passes the forgery")
                .And.NotContain("OK");
            stdout.Should().Contain("hash chain: not present on any row, and the head anchor does not vouch for that under this key")
                .And.NotContain("written before Metatron 0.14", "the anchor shows the log is not simply older than the chain");
            ShouldNotSteerAwayFromTheKey(stdout + stderr);
        }

        var (headExit, _, headErr) = Run("verify", path.DbFile, "--chain-key-env", chainKey.Name, "--head");
        headExit.Should().Be(ExitCode.VerifyProblems, "the head check under the key agrees; stderr was: {0}", headErr);
    }

    [Fact]
    public void A_keyed_log_whose_chain_hashes_were_stripped_has_no_chain_when_checked_without_a_key()
    {
        // Without a key nothing can tell a stripped chain from a log that never had one, so the answer is the
        // chain-absent verdict, not a question about the key.
        using var path = new TempDbPath();
        var factory = SeedStore(path.DbFile, 3, chainKeyProvider: new InMemoryKeyProvider());
        SqliteRaw.Exec(factory, "UPDATE events SET chain_hash = NULL;");

        var (exit, _, stderr) = Run("verify", path.DbFile);

        exit.Should().Be(ExitCode.ChainAbsent, "stderr was: {0}", stderr);
        stderr.Should().Contain("--allow-legacy");
    }

    [Fact]
    public void A_pre_chain_log_opened_by_a_keyed_store_fails_under_its_key_until_RechainLog_signs_it()
    {
        // A keyed store that opens a pre-chain log seeds no anchor over it: on a keyed log a row with no chain hash was
        // written outside the store. Checked under the key, the log fails at its first row and at its missing anchor,
        // never with the chain-absent verdict, whose --allow-legacy would pass a chain stripped from a keyed log.
        var keyProvider = new InMemoryKeyProvider();
        using var path = new TempDbPath();
        var factory = SeedStore(path.DbFile, 3);
        RewindToPreChainSchema(factory);
        using (new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: keyProvider))
        {
            // Opening the store runs the migrations that add the chain column and the head-anchor table.
        }

        using var chainKey = new UniqueEnvironmentVariable(Convert.ToHexString(keyProvider.GetOrCreateKey(SqliteEventStore.ChainKeyName)));

        var (exit, _, stderr) = Run("verify", path.DbFile, "--chain-key-env", chainKey.Name);

        exit.Should().Be(ExitCode.VerifyProblems, "stderr was: {0}", stderr);
        stderr.Should().Contain("Row 1 has no chain hash").And.Contain("keyed").And.Contain("RechainLog");
        stderr.Should().Contain("Head anchor missing on a non-empty log (head sequence 3)");
        stderr.Should().NotContain("--allow-legacy");

        using (var signer = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: keyProvider))
            signer.Maintenance.RechainLog();

        string stdout;
        (exit, stdout, stderr) = Run("verify", path.DbFile, "--chain-key-env", chainKey.Name);
        exit.Should().Be(ExitCode.Ok, "RechainLog signed every row and anchored the head; stderr was: {0}", stderr);
        stdout.Should().Contain("3 chained row(s)");
    }

    [Fact]
    public void A_tampered_first_row_of_an_unkeyed_chain_is_tampering_and_names_no_missing_key()
    {
        // The later links still recompute without a key, which proves the chain is unkeyed: the mismatch is real.
        using var path = new TempDbPath();
        var factory = SeedStore(path.DbFile, 4);
        SqliteRaw.Exec(factory, """UPDATE events SET payload = '{"n":99}' WHERE sequence = 1;""");

        var (exit, stdout, stderr) = Run("verify", path.DbFile);

        exit.Should().Be(ExitCode.VerifyProblems, "stderr was: {0}", stderr);
        stdout.Should().Contain("0 row(s) verified before the first mismatch");
        stderr.Should().Contain("chain hash mismatch at sequence 1").And.Contain("first divergence at sequence 1");
        stderr.Should().NotContain("--chain-key-env", "the chain is proved unkeyed, so a missing key is not a possible cause");
    }

    [Fact]
    public void A_damaged_row_in_a_keyed_chain_verified_without_the_key_is_still_reported()
    {
        using var path = new TempDbPath();
        var factory = SeedStore(path.DbFile, 4, chainKeyProvider: new InMemoryKeyProvider());
        SqliteRaw.Exec(factory, "UPDATE events SET occurred_at = 'garbage' WHERE sequence = 2;");

        var (exit, _, stderr) = Run("verify", path.DbFile);

        exit.Should().Be(ExitCode.VerifyProblems, "a damaged row is a problem whatever key the chain has; stderr was: {0}", stderr);
        stderr.Should().Contain("sequence 2").And.Contain("--chain-key-env", "the chain itself still could not be checked");
        stderr.Should().NotContain("chain hash mismatch", "a mismatch without the key is not evidence of tampering");
    }

    [Theory]
    [InlineData(null, 4, "btreeInitPage() returns error code 11")]
    [InlineData("damaged-index-page", 4, "unable to get the page. error code=11")]
    [InlineData(null, 0, "btreeInitPage() returns error code 11")]
    public void A_damaged_page_no_row_read_reaches_fails_verify(string? password, int events, string sqliteFinding)
    {
        using var path = new TempDbPath();
        var chainKeyProvider = new InMemoryKeyProvider();
        var factory = SeedStore(path.DbFile, events, password, chainKeyProvider);
        using var chainKey = new UniqueEnvironmentVariable(Convert.ToHexString(chainKeyProvider.GetOrCreateKey(SqliteEventStore.ChainKeyName)));
        string[] verify = password is null
            ? ["verify", path.DbFile, "--chain-key-env", chainKey.Name]
            : ["verify", path.DbFile, "--password", password, "--chain-key-env", chainKey.Name];

        var (intactExit, intactOut, intactErr) = Run(verify);
        intactExit.Should().Be(ExitCode.Ok, "stderr was: {0}", intactErr);
        intactOut.Should().Contain(events == 0 ? "verify: empty log, OK." : "verify: OK.");

        // The correlation index holds no row here (no event has a correlation id), and no query verify runs reads it,
        // so only a check of every page finds its damage. In a plaintext file the first byte is the b-tree page type;
        // in an encrypted one any changed byte fails the page's authentication tag.
        var pageSize = SqliteRaw.PragmaInt64(factory, "PRAGMA page_size;");
        var indexRoot = SqliteRaw.PragmaInt64(factory, "SELECT rootpage FROM sqlite_master WHERE name = 'ix_events_correlation';");
        using (var fs = new FileStream(path.DbFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            fs.Seek((indexRoot - 1) * pageSize, SeekOrigin.Begin);
            fs.Write([0xFF, 0xFF, 0xFF, 0xFF]);
        }

        var (exit, stdout, stderr) = Run(verify);

        exit.Should().Be(ExitCode.VerifyProblems, "stdout was: {0}; stderr was: {1}", stdout, stderr);
        // SQLite's page check names the page; an encrypted page that fails its tag cannot be read at all (SQLITE_CORRUPT).
        stderr.Should().Contain("verify: FAIL").And.Contain("page check").And.Contain($"page {indexRoot}: {sqliteFinding}")
            .And.Contain("Restore");
        stdout.Should().NotContain("verify: OK");
        ShouldShowNoStackTrace(stderr);
    }

    [Fact]
    public void An_anchor_that_does_not_match_an_unmoved_head_is_reported_as_what_differs()
    {
        using var path = new TempDbPath();
        var factory = SeedStore(path.DbFile, 4);
        SqliteRaw.WriteHeadAnchorBlob(factory, new byte[ChainHash.Length]);

        var (headExit, headOut, headErr) = Run("verify", path.DbFile, "--head");
        var (fullExit, _, fullErr) = Run("verify", path.DbFile);

        headExit.Should().Be(ExitCode.VerifyProblems, "stderr was: {0}", headErr);
        fullExit.Should().Be(ExitCode.VerifyProblems, "stderr was: {0}", fullErr);
        foreach (var output in new[] { headOut + headErr, fullErr })
        {
            output.Should().Contain("head anchor").And.Contain("sequence 4").And.Contain("does not match the head row");
            output.Should().NotContain("found 4", "the sequences agree; only the anchor's hash differs")
                .And.NotContain("--chain-key-env", "the chain's links recompute without a key, so it is unkeyed");
        }
    }

    // The cause a failed check under a given key names when nothing recomputes under that key, safe reading first.
    private const string BothCauses = "the log was changed, or this is not the key the writer used";

    // With a key given, no verdict may read as a key problem or send the user to a check without the key: a forger
    // without the key can make a changed log look like one, and the check without the key passes the forgery.
    private static void ShouldNotSteerAwayFromTheKey(string output) =>
        output.Should().NotContain("without --chain-key-env", "a check without the key passes a keyless forgery")
            .And.NotContain("CANNOT VERIFY", "a check under a given key always reaches a verdict")
            .And.NotContain("has no key");

    // What an attacker without the chain key can do with write access and the public ChainHash: recompute, unkeyed,
    // every link from fromSequence to the head (each from its predecessor's stored hash), then the head anchor over
    // the new head. Each row is framed as stored; the seeded stores hold every payload as TEXT, framed as its UTF-8.
    private static void RechainUnkeyedFrom(SqliteConnectionFactory factory, long fromSequence)
    {
        using var connection = factory.Open();
        var rows = new List<(ChainFrame Frame, byte[] Hash)>();
        using (var read = connection.CreateCommand())
        {
            // Every row in chain order: the columns the chain frames, then the stored link.
            read.CommandText =
                """
                SELECT sequence, id, occurred_at, stream_id, kind, payload_codec, payload, schema_version,
                       correlation_id, causation_id, metadata, chain_hash
                FROM events ORDER BY sequence;
                """;
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                var frame = new ChainFrame
                {
                    Sequence = reader.GetInt64(0),
                    Id = reader.GetString(1),
                    OccurredAtText = reader.GetString(2),
                    StreamId = reader.GetString(3),
                    Kind = reader.GetString(4),
                    PayloadCodec = reader.GetInt64(5),
                    StoredPayload = Encoding.UTF8.GetBytes(reader.GetString(6)),
                    SchemaVersion = reader.GetInt32(7),
                    CorrelationId = reader.IsDBNull(8) ? null : reader.GetString(8),
                    CausationId = reader.IsDBNull(9) ? null : reader.GetString(9),
                    Metadata = reader.IsDBNull(10) ? null : reader.GetString(10),
                };
                rows.Add((frame, reader.IsDBNull(11) ? [] : reader.GetFieldValue<byte[]>(11)));
            }
        }

        var previous = ChainHash.Genesis;
        foreach (var (frame, stored) in rows)
        {
            if (frame.Sequence < fromSequence)
            {
                previous = stored;
                continue;
            }

            previous = ChainHash.Compute(null, previous, frame);
            using var write = connection.CreateCommand();
            write.CommandText = "UPDATE events SET chain_hash = $hash WHERE sequence = $sequence;";
            write.Parameters.AddWithValue("$hash", previous);
            write.Parameters.AddWithValue("$sequence", frame.Sequence);
            write.ExecuteNonQuery();
        }

        var head = rows[^1].Frame.Sequence;
        using var anchor = connection.CreateCommand();
        // chain_head holds the one anchor row, id = 1: the head it names and the anchor over that head's link.
        anchor.CommandText = "UPDATE chain_head SET head_sequence = $sequence, head_anchor = $anchor WHERE id = 1;";
        anchor.Parameters.AddWithValue("$sequence", head);
        anchor.Parameters.AddWithValue("$anchor", ChainHash.ComputeHeadAnchor(null, head, previous));
        anchor.ExecuteNonQuery();
    }
}
