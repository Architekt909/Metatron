using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Metatron.Tool;
using Metatron.Trace;
using static Metatron.Tests.Fakes.InspectorCli;

namespace Metatron.Tests;

/// <summary>
/// L3 for the `metatron` CLI (ADR-0016), driven in-process through <c>Program.Run</c> against real databases: the
/// four verbs on an encrypted database with a compressed payload, verify's verdicts on keyed and unkeyed chains, a
/// truncated tail, a removed or stale head anchor, a missing chain and a benign sequence gap, the encrypted-export
/// acknowledgement, and the classified exit code and message of each open or read failure.
/// </summary>
public sealed class MetatronToolTests
{
    [Fact]
    public void The_cli_inspects_reports_exports_and_verifies_an_encrypted_database_read_only()
    {
        const string password = "cli-smoke";
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Password = password,
            Pooling = false,
        });

        // A representative database: encrypted, one zstd-compressed payload, one causality-stamped event. The events
        // are read back through the store before the tool runs, as the reference the export must reproduce.
        var paddedPayload = $$"""{"n":2,"pad":"{{new string('x', 200)}}"}""";
        IReadOnlyList<EventEnvelope> stored;
        using (var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator(), new ZstdPayloadCodec(), compressionMinBytes: 64))
        {
            store.Append(new EventData { StreamId = "a", Kind = "t.v1", Payload = """{"n":1}""", SchemaVersion = 1, CorrelationId = "run-1" });
            store.Append(new EventData { StreamId = "b", Kind = "t.v1", Payload = paddedPayload, SchemaVersion = 1 });
            store.Append(new EventData { StreamId = "a", Kind = "t.v1", Payload = """{"n":3}""", SchemaVersion = 1 });
            stored = store.ReadFrom(0);
        }

        SqliteRaw.ReadPayloadCodec(factory, 2).Should().NotBe(0, "event #2 must be stored compressed for the decode checks below to mean anything");

        // inspect: lists all events, decoding the compressed payload like a real read would.
        var (exit, stdout, _) = Run("inspect", path.DbFile, "--password", password);
        exit.Should().Be(ExitCode.Ok);
        stdout.Should().Contain("#1").And.Contain("#3").And.Contain("run-1").And.Contain("3 event(s) shown.");
        stdout.Should().Contain(paddedPayload[..40], "inspect prints the decoded payload of the compressed event, not its stored bytes");

        // inspect --stream: only that stream's events.
        (exit, stdout, _) = Run("inspect", path.DbFile, "--password", password, "--stream", "a");
        exit.Should().Be(ExitCode.Ok);
        stdout.Should().Contain("#1").And.Contain("#3").And.NotContain("#2");

        // stats: counts, range, per-stream sizes.
        (exit, stdout, _) = Run("stats", path.DbFile, "--password", password);
        exit.Should().Be(ExitCode.Ok);
        stdout.Should().Contain("events         : 3").And.Contain("sequence range : 1..3").And.Contain("a:").And.Contain("b:");

        // export: the NDJSON out is the trace format, and it parses back to exactly the events the store holds. This is
        // an ENCRYPTED store, so the plaintext export to stdout needs the explicit acknowledgement + --force (ADR-0039).
        (exit, stdout, _) = Run("export", path.DbFile, "--password", password, "--allow-plaintext-export", "--force");
        exit.Should().Be(ExitCode.Ok);
        NdjsonEventFormat.ReadAll(new StringReader(stdout)).Should().BeEquivalentTo(stored, options => options.WithStrictOrdering(),
            "every field of every event, the decoded compressed payload included, survives the export");

        // verify: healthy log passes.
        (exit, stdout, _) = Run("verify", path.DbFile, "--password", password);
        exit.Should().Be(ExitCode.Ok);
        stdout.Should().Contain("verify: OK");

        // wrong password fails loudly with the "cannot decrypt" exit code (ADR-0039), not a crash.
        (exit, _, _) = Run("stats", path.DbFile, "--password", "wrong");
        exit.Should().Be(ExitCode.CannotDecrypt);

        // A missing file is its own failure class (ADR-0039). The inspector is read-only, so it must not create an
        // empty database in its place. The name is unique, so no earlier run can have left a file there.
        var absent = Path.Combine(Path.GetTempPath(), $"metatron-absent-{Guid.NewGuid():N}.db");
        (exit, _, _) = Run("stats", absent, "--password", password);
        exit.Should().Be(ExitCode.DatabaseNotFound);
        File.Exists(absent).Should().BeFalse("the inspector never creates the database it was asked to read");

        // Punch a hole mid-log (raw SQL, exactly what verify exists to catch), then verify must FAIL.
        SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence = 2;");

        (exit, _, _) = Run("verify", path.DbFile, "--password", password);
        exit.Should().Be(ExitCode.VerifyProblems, "a gap inside the retained range is exactly what structural verify reports");

        // usage error
        (exit, _, _) = Run("frobnicate", path.DbFile);
        exit.Should().Be(ExitCode.UsageError);
    }

    [Fact]
    public void Verify_walks_keyed_chains_with_the_key_and_fails_loudly_without_it()
    {
        const string password = "cli-chain";
        using var path = new TempDbPath();
        // InMemoryKeyProvider derives the key deterministically from the name, so the test can hand the
        // CLI the exact same key the writer used.
        var keyProvider = new InMemoryKeyProvider();
        SeedStore(path.DbFile, 2, password, keyProvider);
        using var chainKey = new UniqueEnvironmentVariable(Convert.ToHexString(keyProvider.GetOrCreateKey(SqliteEventStore.ChainKeyName)));

        var (exit, stdout, _) = Run("verify", path.DbFile, "--password", password, "--chain-key-env", chainKey.Name);
        exit.Should().Be(ExitCode.Ok);
        stdout.Should().Contain("keyed (HMAC-SHA256)").And.Contain("2 chained row(s)").And.Contain("verify: OK");

        // Without the key, a keyed chain cannot be verified, and the tool says that rather than reporting tampering.
        (exit, _, _) = Run("verify", path.DbFile, "--password", password);
        exit.Should().Be(ExitCode.ChainKeyNeeded);
    }

    [Fact]
    public void Verify_catches_a_truncated_tail_via_the_head_anchor()
    {
        // The headline ADR-0025 detection through the CLI: dropping the newest rows leaves a shorter,
        // internally-consistent chain (the structural + chain walks both pass), so ONLY the head anchor
        // exposes it, and `metatron verify` fails on a truncated tail instead of reporting OK.
        const string password = "cli-tail";
        using var path = new TempDbPath();
        var keyProvider = new InMemoryKeyProvider();
        var factory = SeedStore(path.DbFile, 5, password, keyProvider);
        using var chainKey = new UniqueEnvironmentVariable(Convert.ToHexString(keyProvider.GetOrCreateKey(SqliteEventStore.ChainKeyName)));

        // Healthy: chain + head anchor both verify.
        var (exit, stdout, _) = Run("verify", path.DbFile, "--password", password, "--chain-key-env", chainKey.Name);
        exit.Should().Be(ExitCode.Ok);
        stdout.Should().Contain("head anchor: present");

        // --head on the same KEYED log must honor --chain-key-env, or it recomputes the anchor UNKEYED and
        // a healthy keyed log reads as a false AnchorMismatch (ADR-0052 CLI keyed path).
        var (headExit, headOut, _) = Run("verify", path.DbFile, "--password", password, "--chain-key-env", chainKey.Name, "--head");
        headExit.Should().Be(ExitCode.Ok, "--head must verify a keyed log's anchor under --chain-key-env");
        headOut.Should().ContainEquivalentOf("intact");

        // A different tool drops the two newest rows; the survivors 1..3 still chain cleanly.
        SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence > 3;");

        (exit, _, _) = Run("verify", path.DbFile, "--password", password, "--chain-key-env", chainKey.Name);
        exit.Should().Be(ExitCode.VerifyProblems, "the head anchor catches a truncated tail the chain walk alone cannot");

        // --head (keyed) ALSO catches the truncated tail in O(1).
        var (headBrokenExit, _, _) = Run("verify", path.DbFile, "--password", password, "--chain-key-env", chainKey.Name, "--head");
        headBrokenExit.Should().Be(ExitCode.VerifyProblems, "--head catches the truncated tail under the chain key too");
    }

    [Fact]
    public void Verify_head_on_a_healthy_keyed_log_without_the_key_says_the_key_is_needed()
    {
        // A HEALTHY keyed log verified with --head but WITHOUT --chain-key-env: neither the anchor nor the newest links
        // recompute without a key, which is what a keyed chain looks like to a verifier without its key. It is not
        // verified, so it is not OK; it is not tampered with either, so it is not an integrity failure, and "recorded
        // 5, found 5" would describe a sequence mismatch that does not exist.
        const string password = "cli-head-hint";
        using var path = new TempDbPath();
        SeedStore(path.DbFile, 5, password, new InMemoryKeyProvider());

        var (exit, stdout, stderr) = Run("verify", path.DbFile, "--password", password, "--head");

        exit.Should().Be(ExitCode.ChainKeyNeeded, "stdout was: {0}; stderr was: {1}", stdout, stderr);
        stderr.Should().Contain("keyed").And.Contain("--chain-key-env", "the message names the missing chain key");
        (stdout + stderr).Should().NotContain("found 5", "equal sequences are not a sequence mismatch").And.NotContain("FAIL");
    }

    [Fact]
    [Trait("Category", "Release")] // 12 s on the Mac, suite of 2026-11-09
    public void Verify_fails_closed_when_the_head_anchor_row_is_deleted_on_a_migrated_log()
    {
        // The CLI twin of the store's ADR-0025 anchor-laundering check. Deleting the chain_head ROW from a non-empty,
        // anchor-migrated log is the anchor-laundering move: the survivors still chain cleanly, so the structural and
        // chain walks pass, and ONLY the head anchor would expose a truncated tail. The store's VerifyIntegrity,
        // `verify --head` and full `verify` must all fail closed on it; reporting "not present (legacy)" with exit 0
        // would let the two verbs disagree.
        const string password = "cli-launder";
        using var path = new TempDbPath();
        var factory = SeedStore(path.DbFile, 5, password);

        // Healthy: full verify passes and reports the anchor present.
        var (healthyExit, healthyOut, _) = Run("verify", path.DbFile, "--password", password);
        healthyExit.Should().Be(ExitCode.Ok);
        healthyOut.Should().Contain("head anchor: present");

        // Launder the anchor: delete the committed head-anchor row on the otherwise-intact migrated log.
        SqliteRaw.Exec(factory, "DELETE FROM chain_head WHERE id = 1;");

        // Full verify fails closed, rather than reporting "not present (legacy)" and exit 0.
        var (launderedExit, _, launderedErr) = Run("verify", path.DbFile, "--password", password);
        launderedExit.Should().Be(ExitCode.VerifyProblems,
            "a missing anchor row on a non-empty, migrated log is tampering — full verify must fail closed, matching --head and the store");
        launderedErr.Should().ContainEquivalentOf("anchor", "the failure must name the missing head anchor");

        // And --head agrees: both verbs reject the laundered log.
        var (headExit, _, _) = Run("verify", path.DbFile, "--password", password, "--head");
        headExit.Should().Be(ExitCode.VerifyProblems, "the two verify verbs must agree that a laundered anchor is a failure");
    }

    [Fact]
    public void Verify_head_fails_closed_when_the_whole_log_is_emptied_but_the_anchor_remembers_a_head()
    {
        // The worst tail loss is a truncation to zero: every row deleted, while the ADR-0025 anchor still records
        // head_sequence=5. The O(1) `verify --head` path must consult the anchor before treating an empty events table
        // as vacuously intact: the anchor remembers events that are gone, which is data loss, not emptiness. Full
        // `verify` catches it through its sequence-drift check, and the two verbs agree.
        const string password = "cli-emptied";
        using var path = new TempDbPath();
        var factory = SeedStore(path.DbFile, 5, password);

        // Healthy: --head verifies the anchor and reports intact.
        var (healthyHeadExit, healthyHeadOut, _) = Run("verify", path.DbFile, "--password", password, "--head");
        healthyHeadExit.Should().Be(ExitCode.Ok);
        healthyHeadOut.Should().ContainEquivalentOf("intact");

        // Total truncation: delete every event row, but leave the head anchor (which still records head_sequence=5).
        SqliteRaw.Exec(factory, "DELETE FROM events;");

        // --head fails closed: an emptied log whose anchor remembers a non-zero head is total truncation, not a fresh
        // log, so reporting it "Empty" and exit 0 would hide the loss.
        var (emptiedHeadExit, _, emptiedHeadErr) = Run("verify", path.DbFile, "--password", password, "--head");
        emptiedHeadExit.Should().Be(ExitCode.VerifyProblems, "an emptied events table with a stale head anchor is total truncation, not emptiness");
        emptiedHeadErr.Should().ContainEquivalentOf("truncat", "the failure must name the tail truncation, not report an empty log");

        // Full verify agrees: both verbs reject the emptied log with the stale anchor.
        var (emptiedFullExit, _, _) = Run("verify", path.DbFile, "--password", password);
        emptiedFullExit.Should().Be(ExitCode.VerifyProblems, "full verify and --head must agree that an emptied log with a stale anchor is a failure");
    }

    [Fact]
    public void Inspect_on_an_encrypted_db_without_the_right_key_fails_with_an_actionable_message()
    {
        const string password = "cli-encrypted";
        using var path = new TempDbPath();
        SeedStore(path.DbFile, 1, password);

        // No key at all (the natural first attempt): must GUIDE the user, not leak "file is not a database".
        var (exit, _, stderr) = Run("inspect", path.DbFile);
        exit.Should().Be(ExitCode.CannotDecrypt, "an encrypted DB opened without a key is the 'cannot decrypt' class");
        stderr.Should().NotContain("file is not a database", "the raw SQLite error must not leak to the user");
        stderr.Should().ContainEquivalentOf("encrypt").And.ContainEquivalentOf("--password");

        // Wrong key: equally clear, and still no raw SQLite text.
        (exit, _, stderr) = Run("inspect", path.DbFile, "--password", "the-wrong-key");
        exit.Should().Be(ExitCode.CannotDecrypt);
        stderr.Should().NotContain("file is not a database");
        stderr.Should().ContainEquivalentOf("password");
    }

    [Fact]
    [Trait("Category", "Release")] // 15 s on the Mac, suite of 2026-11-09
    public void Inspect_on_a_corrupt_database_fails_with_an_actionable_message_not_a_raw_vendor_error()
    {
        // A corrupt-but-recognizable Metatron database (a damaged storage page: disk rot or a torn write) opens
        // cleanly, because page 1 and sqlite_master are intact, but raises SQLITE_CORRUPT (11) the moment a verb reads
        // the events table. The inspector classifies it: an actionable message and the dedicated Corrupt exit code,
        // never the raw "database disk image is malformed" vendor text or the generic exit code. It is the
        // SQLITE_CORRUPT twin of the code-26 wrong-key or foreign-file case.
        using var path = new TempDbPath();
        // Plaintext pages, so a byte-smash deterministically malforms the b-tree (an encrypted page would fail its
        // per-page authentication as code 26 instead).
        var factory = SeedStore(path.DbFile, 20);

        // Empty the -wal into the main .db so the on-disk smash below is exactly what the reader sees, then read
        // the events table's b-tree root page number and the page size to target the smash precisely.
        SqliteRaw.Exec(factory, "PRAGMA wal_checkpoint(TRUNCATE);");
        var pageSize = SqliteRaw.PragmaInt64(factory, "PRAGMA page_size;");
        var rootPage = EventsRootPage(factory);

        // Smash the events b-tree root page: its page-type byte (and the rest) become 0xFF, an invalid b-tree page.
        // Page 1 (DB header + sqlite_master) is untouched, so the file still OPENS as a database; the corruption
        // surfaces only when `inspect` traverses the events table.
        OverwriteWithFf(path.DbFile, (rootPage - 1) * pageSize, (int)pageSize);
        var damaged = File.ReadAllBytes(path.DbFile);

        var (exit, _, stderr) = Run("inspect", path.DbFile);

        exit.Should().Be(ExitCode.Corrupt, "a corrupt storage page on an otherwise-valid Metatron DB is its own failure class, not the generic catch-all");
        stderr.Should().NotContain("disk image is malformed", "the raw SQLite vendor text must never leak to the user");
        stderr.Should().NotContainEquivalentOf("SQLite Error 11", "no raw vendor error code in the message");
        stderr.Should().ContainEquivalentOf("corrupt").And.ContainEquivalentOf("restore", "the operator must be told what to DO — restore from a backup or a replica");
        File.ReadAllBytes(path.DbFile).Should().Equal(damaged, "the inspector never writes to the evidence it reports on");
    }

    [Fact]
    public void Inspect_on_a_corrupt_page_one_is_classified_as_corrupt_not_a_raw_error()
    {
        // Page 1 (the sqlite_master b-tree) is corrupt, so the read-only open itself raises SQLITE_CORRUPT (11). The
        // inspector reports a clean "corrupt" message and the dedicated exit code, and it never retries the open
        // read-write: a read-write open can run WAL recovery and checkpoint damaged frames INTO the .db, changing the
        // evidence the inspector exists to diagnose. ToolOpenTests holds the unchanged-bytes proof with WAL frames
        // present; this test holds the classification.
        using var path = new TempDbPath();
        var factory = SeedStore(path.DbFile, 5);
        SqliteRaw.Exec(factory, "PRAGMA wal_checkpoint(TRUNCATE);");
        var pageSize = SqliteRaw.PragmaInt64(factory, "PRAGMA page_size;");

        // Smash page 1 AFTER the 100-byte file header: the header stays valid (still recognized as a SQLite DB, not
        // code 26), but the sqlite_master b-tree is garbage, so even the read-only open's schema read raises code 11.
        const int fileHeaderBytes = 100;
        OverwriteWithFf(path.DbFile, fileHeaderBytes, (int)pageSize - fileHeaderBytes);
        var damaged = File.ReadAllBytes(path.DbFile);

        var (exit, _, stderr) = Run("inspect", path.DbFile);
        exit.Should().Be(ExitCode.Corrupt, "a corrupt page-1 database is a corruption failure class, not the generic catch-all");
        stderr.Should().ContainEquivalentOf("corrupt", "the operator must be told the database is corrupt");
        stderr.Should().NotContainEquivalentOf("SQLite Error 11", "no raw vendor error code leaks");
        File.ReadAllBytes(path.DbFile).Should().Equal(damaged, "the inspector never writes to the evidence it reports on");
    }

    [Fact]
    public void Inspect_on_a_corrupt_compressed_payload_fails_with_an_actionable_corrupt_message_not_a_raw_vendor_error()
    {
        // A corrupt or truncated zstd payload surfaces as a typed corruption, a clean message and the dedicated Corrupt
        // exit code, exactly like SQLITE_CORRUPT: never the raw ZstdSharp.ZstdException and its stack trace.
        using var path = new TempDbPath();
        var factory = PlaintextFactory(path.DbFile);
        // A large, highly compressible payload so the store stores it as a zstd BLOB (codec 1), not verbatim TEXT.
        var big = $$"""{"data":"{{new string('x', 2000)}}"}""";
        using (var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator(), payloadCodec: new ZstdPayloadCodec()))
            store.Append(new EventData { StreamId = "a", Kind = "t.v1", Payload = big, SchemaVersion = 1 });

        // Corrupt the stored compressed blob to bytes that are not a valid zstd frame, leaving the codec marker = 1.
        SqliteRaw.Exec(factory, "UPDATE events SET payload = x'DEADBEEFDEADBEEFDEADBEEF' WHERE sequence = 1;");

        var (exit, _, stderr) = Run("inspect", path.DbFile);

        exit.Should().Be(ExitCode.Corrupt, "a corrupt compressed payload is a corruption failure class, not the generic catch-all");
        stderr.Should().ContainEquivalentOf("corrupt", "the operator must be told the data is corrupt");
        stderr.Should().NotContain("ZstdException", "the raw vendor exception type must never leak to the user");
    }

    [Fact]
    public void Cli_help_and_argument_validation_are_friendly()
    {
        // --help and no-args print usage to STDOUT with exit 0 (the README tells users to run it; a help
        // request is not an error).
        var (exit, stdout, _) = Run("--help");
        exit.Should().Be(ExitCode.Ok);
        stdout.Should().Contain("usage:").And.Contain("metatron");

        (exit, stdout, _) = Run();
        exit.Should().Be(ExitCode.Ok);
        stdout.Should().Contain("usage:");

        const string password = "cli-args";
        using var path = new TempDbPath();
        SeedStore(path.DbFile, 2, password);

        // A negative --limit must be REJECTED, never become an unbounded SQLite LIMIT that dumps all.
        (exit, _, _) = Run("inspect", path.DbFile, "--password", password, "--limit", "-1");
        exit.Should().Be(ExitCode.UsageError);

        // A non-numeric or overflowing numeric option is an actionable usage error, not a stack-trace crash.
        (exit, _, _) = Run("inspect", path.DbFile, "--password", password, "--last", "99999999999999999999");
        exit.Should().Be(ExitCode.UsageError);
        (exit, _, _) = Run("inspect", path.DbFile, "--password", password, "--limit", "abc");
        exit.Should().Be(ExitCode.UsageError);

        // An unknown flag (a typo like --passwrod) is rejected loudly, not silently ignored.
        (exit, _, _) = Run("inspect", path.DbFile, "--password", password, "--passwrod", "x");
        exit.Should().Be(ExitCode.UsageError);

        // A healthy positive limit still works.
        (exit, stdout, _) = Run("inspect", path.DbFile, "--password", password, "--limit", "1");
        exit.Should().Be(ExitCode.Ok);
        stdout.Should().Contain("1 event(s) shown.");

        // verify on an UNKEYED chain reports OK but DISCLOSES the unkeyed caveat (no false tamper-proof sense).
        (exit, stdout, _) = Run("verify", path.DbFile, "--password", password);
        exit.Should().Be(ExitCode.Ok);
        stdout.Should().Contain("verify: OK").And.Contain("UNKEYED");
    }

    [Fact]
    public void Export_of_an_encrypted_store_requires_an_explicit_plaintext_acknowledgement()
    {
        // ADR-0039: `metatron export` on an ENCRYPTED store produces DECODED plaintext NDJSON — turning an
        // encrypted ledger into clear text (a CI log archived in the open is the classic leak). It must refuse
        // without an explicit --allow-plaintext-export, and refuse the stdout target unless --force is also
        // given. A plaintext store exports unchanged (its data is already clear at rest).
        const string password = "cli-export-ack";
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Password = password, Pooling = false });
        using (var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator()))
        {
            store.Append(new EventData { StreamId = "a", Kind = "t.v1", Payload = """{"secret":"top"}""", SchemaVersion = 1 });
            store.Append(new EventData { StreamId = "a", Kind = "t.v1", Payload = """{"secret":"more"}""", SchemaVersion = 1 });
        }

        // No acknowledgement → refuse, and DO NOT emit any of the payload.
        var (exit, stdout, stderr) = Run("export", path.DbFile, "--password", password);
        exit.Should().Be(ExitCode.Failure, "exporting an encrypted store as plaintext needs an explicit acknowledgement");
        stdout.Should().NotContain("secret", "no decoded payload may be written before the guard");
        stderr.Should().ContainEquivalentOf("encrypted").And.ContainEquivalentOf("--allow-plaintext-export");

        // Acknowledged but to stdout without --force → still refuse (stdout is the easiest place to leak it).
        (exit, stdout, stderr) = Run("export", path.DbFile, "--password", password, "--allow-plaintext-export");
        exit.Should().Be(ExitCode.Failure, "a plaintext export to stdout needs --force on top of the acknowledgement");
        stdout.Should().NotContain("secret");
        stderr.Should().ContainEquivalentOf("stdout").And.ContainEquivalentOf("--force");

        // Acknowledged + --force → the plaintext export to stdout proceeds.
        (exit, stdout, _) = Run("export", path.DbFile, "--password", password, "--allow-plaintext-export", "--force");
        exit.Should().Be(ExitCode.Ok, "with both the acknowledgement and --force, the operator has opted in");
        NdjsonEventFormat.ReadAll(new StringReader(stdout)).Should().HaveCount(2);

        // Acknowledged + --output FILE → proceeds (a file target is the recommended path).
        var outFile = Path.Combine(Path.GetTempPath(), $"metatron-export-{Guid.NewGuid():N}.ndjson");
        try
        {
            (exit, stdout, _) = Run("export", path.DbFile, "--password", password, "--allow-plaintext-export", "--output", outFile);
            exit.Should().Be(ExitCode.Ok);
            stdout.Should().Contain("Exported 2 event(s)");
            NdjsonEventFormat.ReadAll(new StringReader(File.ReadAllText(outFile))).Should().HaveCount(2);
        }
        finally
        {
            File.Delete(outFile);
        }
    }

    [Fact]
    public void Export_of_a_plaintext_store_needs_no_acknowledgement()
    {
        // The flip side of ADR-0039: an unencrypted store is already plaintext at rest, so exporting it reveals
        // nothing new — no acknowledgement required, to stdout or a file.
        using var path = new TempDbPath();
        SeedStore(path.DbFile, 1);

        var (exit, stdout, _) = Run("export", path.DbFile);
        exit.Should().Be(ExitCode.Ok, "a plaintext store exports without an acknowledgement");
        NdjsonEventFormat.ReadAll(new StringReader(stdout)).Should().HaveCount(1);
    }

    [Fact]
    [Trait("Category", "Release")] // 11 s on the Mac, suite of 2026-11-09
    public void Verify_fails_with_a_distinct_code_when_the_tamper_evident_chain_is_absent()
    {
        // ADR-0039: a log with NO tamper-evident hash chain has its entire cryptographic protection layer missing,
        // so "verify: OK" would falsely read "all safe". It fails with a DISTINCT "cannot verify" code, neither Ok
        // (a false success) nor VerifyProblems (which means a concrete defect was found). --allow-legacy downgrades
        // it to a printed caveat so a known-legacy log can still be inspected.
        const string password = "cli-nochain";
        using var path = new TempDbPath();
        var factory = SeedStore(path.DbFile, 3, password);

        // Strip the entire protection layer out of band — every chain hash NULL, the head anchor gone: exactly
        // a pre-0.14 log shape (or a chain stripped by an attacker).
        SqliteRaw.Exec(factory, "UPDATE events SET chain_hash = NULL; DELETE FROM chain_head;");

        // Default: a chain-less log is a 'cannot verify' failure, NOT a false success.
        var (exit, stdout, stderr) = Run("verify", path.DbFile, "--password", password);
        exit.Should().Be(ExitCode.ChainAbsent, "a log with no tamper-evident chain cannot be cryptographically verified");
        stdout.Should().NotContain("verify: OK");
        stderr.Should().ContainEquivalentOf("no tamper-evident hash chain").And.ContainEquivalentOf("--allow-legacy");

        // --allow-legacy: a known-legacy log can be inspected; the caveat is printed.
        (exit, stdout, _) = Run("verify", path.DbFile, "--password", password, "--allow-legacy");
        exit.Should().Be(ExitCode.Ok, "--allow-legacy downgrades the missing chain to a printed caveat");
        stdout.Should().Contain("OK (structural)").And.ContainEquivalentOf("NO tamper-evident hash chain");
    }

    [Fact]
    public void Verify_does_not_flag_a_benign_autoincrement_rollback_gap_when_the_chain_is_intact()
    {
        // ADR-0039: a rolled-back transaction skips an AUTOINCREMENT sequence value, leaving a non-contiguous but
        // perfectly valid log (e.g. 1, 2, 4). The chain proves no row was actually lost (deleting a real
        // middle row would break the successor's chain link), so verify must NOT report the gap as corruption
        // when a chain is present and validates. A REAL deleted middle row must still FAIL (detected by the chain).
        const string password = "cli-rollback-gap";
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Password = password, Pooling = false });
        using (var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator()))
        {
            store.Append(new EventData { StreamId = "a", Kind = "t.v1", Payload = """{"n":1}""", SchemaVersion = 1 });
            store.Append(new EventData { StreamId = "a", Kind = "t.v1", Payload = """{"n":2}""", SchemaVersion = 1 });
            // Force the AUTOINCREMENT counter forward as a rolled-back INSERT of sequence 3 would, so the next
            // real append lands at sequence 4 — a genuine gap that is NOT a lost row.
            SqliteRaw.Exec(factory, "UPDATE sqlite_sequence SET seq = 3 WHERE name = 'events';");

            store.Append(new EventData { StreamId = "a", Kind = "t.v1", Payload = """{"n":4}""", SchemaVersion = 1 });
        }

        // The rollback gap (sequences 1,2,4) must verify OK — the chain validated, so the gap is benign.
        var (exit, stdout, _) = Run("verify", path.DbFile, "--password", password);
        exit.Should().Be(ExitCode.Ok, "a benign rollback gap is not corruption when the hash chain proves completeness");
        stdout.Should().Contain("retained range 1..4").And.Contain("verify: OK");
        stdout.Should().NotContain("sequence gap");

        // Now delete a REAL middle row (sequence 2): the chain link from sequence 4's predecessor no longer
        // matches, so verify must FAIL — the chain remains the authority on a genuinely lost row.
        SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence = 2;");

        (exit, _, _) = Run("verify", path.DbFile, "--password", password);
        exit.Should().Be(ExitCode.VerifyProblems, "a genuinely deleted middle row breaks the chain and must still fail verify");
    }

    [Fact]
    public void Open_failures_map_to_distinct_documented_exit_codes_with_no_raw_vendor_leak()
    {
        // ADR-0039: every open-failure class the CLI can hit must surface an ACTIONABLE message (never the raw
        // "SQLite Error 26: file is not a database") AND its own distinct, documented exit code — so a script
        // can branch on WHY the open failed (missing file vs. needs-a-key vs. foreign file), not just "it failed".
        const string password = "cli-exitcodes";
        using var path = new TempDbPath();
        SeedStore(path.DbFile, 1, password);

        // The file simply isn't there. Distinct from any open failure: a script can tell "wrong path" from
        // "wrong key" without parsing the message.
        var absent = Path.Combine(Path.GetTempPath(), $"metatron-absent-{Guid.NewGuid():N}.db");
        var (exit, _, stderr) = Run("verify", absent);
        exit.Should().Be(ExitCode.DatabaseNotFound, "a missing database file is its own failure class");
        stderr.Should().ContainEquivalentOf("not found");
        File.Exists(absent).Should().BeFalse("the inspector never creates the database it was asked to read");

        // Encrypted database opened with NO key. Must guide to --password, not leak the vendor text.
        (exit, _, stderr) = Run("verify", path.DbFile);
        exit.Should().Be(ExitCode.CannotDecrypt, "an encrypted DB opened without a key is the 'needs a key' failure class");
        stderr.Should().NotContain("file is not a database");
        stderr.Should().ContainEquivalentOf("encrypt").And.ContainEquivalentOf("--password");

        // Encrypted database opened with the WRONG key. Same class, clearer wording.
        (exit, _, stderr) = Run("verify", path.DbFile, "--password", "the-wrong-key");
        exit.Should().Be(ExitCode.CannotDecrypt, "a wrong key is the same 'cannot decrypt' failure class as a missing key");
        stderr.Should().NotContain("file is not a database");
        stderr.Should().ContainEquivalentOf("password");

        // A file that is not a database at all (plain text, no SQLite header, no encryption) is reported as not a
        // database, with its own code, and never as "looks encrypted": it is too small to be an encrypted database.
        var foreign = Path.Combine(Path.GetTempPath(), $"metatron-foreign-{Guid.NewGuid():N}.bin");
        File.WriteAllText(foreign, "this is not a sqlite database at all, just some text\n");
        try
        {
            (exit, _, stderr) = Run("verify", foreign);
            exit.Should().Be(ExitCode.NotADatabase, "a foreign/corrupt non-SQLite file is distinct from an encrypted one");
            stderr.Should().NotContain("file is not a database", "even the raw-text case must not leak the vendor message");
            stderr.Should().ContainEquivalentOf("not a").And.ContainEquivalentOf("database");
            stderr.Should().NotContainEquivalentOf("looks encrypted", "a plaintext non-DB must not be misreported as encrypted");
        }
        finally
        {
            File.Delete(foreign);
        }
    }

    [Fact]
    public void Verify_head_reports_intact_on_a_clean_log_and_fails_on_a_truncated_tail()
    {
        // ADR-0052 CLI surface: --head runs the O(1) VerifyHead check without walking the full chain. A clean log
        // passes; a tail-truncated log fails with the same integrity-failure code as a full verify, because the
        // exit-code convention is unified across all integrity checks.
        const string password = "cli-head-check";
        using var path = new TempDbPath();
        var factory = SeedStore(path.DbFile, 5, password);

        // Clean log — head is intact.
        var (exit, stdout, _) = Run("verify", path.DbFile, "--password", password, "--head");
        exit.Should().Be(ExitCode.Ok, "--head on a clean log must pass");
        stdout.Should().ContainEquivalentOf("intact").And.Contain("5", "head sequence 5 must appear");
        stdout.Should().ContainEquivalentOf("verify --head: OK");
        stdout.Should().Contain("UNKEYED", "an unkeyed anchor is one anybody who can edit rows can recompute, as a full verify says");

        // Truncate the tail out of band — drop the two newest rows.
        SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence > 3;");

        // Broken log — tail truncated; the integrity-failure code, same as full verify.
        var (exitBroken, _, stderrBroken) = Run("verify", path.DbFile, "--password", password, "--head");
        exitBroken.Should().Be(ExitCode.VerifyProblems, "--head on a tail-truncated log is an integrity failure");
        stderrBroken.Should().ContainEquivalentOf("FAIL", "a broken head check must print the failure to stderr");
    }

    // The page number of the events table's b-tree root, from the schema table.
    private static long EventsRootPage(SqliteConnectionFactory factory)
    {
        using var connection = factory.Open();
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT rootpage FROM sqlite_master WHERE name = 'events';";
        return (long)query.ExecuteScalar()!;
    }

    // Overwrites `length` bytes of the file at `offset` with 0xFF, which no SQLite page or b-tree header accepts.
    private static void OverwriteWithFf(string file, long offset, int length)
    {
        using var fs = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        fs.Seek(offset, SeekOrigin.Begin);
        var garbage = new byte[length];
        Array.Fill(garbage, (byte)0xFF);
        fs.Write(garbage);
    }
}
