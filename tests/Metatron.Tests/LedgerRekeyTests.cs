using System.Security.Cryptography;
using Metatron;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Microsoft.Data.Sqlite;

namespace Metatron.Tests;

/// <summary>
/// The faithful, identity-preserving ledger re-key (Metatron ADR-0075): rotating all three key layers at once — the
/// whole-DB at-rest password, the crypto-shredding payload master, and the tamper-evident chain HMAC key — must
/// produce a ledger that opens under the new keys, passes full integrity verification, and replays IDENTICALLY. The
/// happy path proves replay-identity across a multi-stream, compressed-and-encrypted ledger; the unhappy paths prove
/// it is fail-closed (a tampered or unopenable source aborts with no target and leaves the source intact, never
/// leaking a raw vendor error), idempotent on a completed re-run, and that a crypto-shredded stream stays shredded.
/// </summary>
public sealed class LedgerRekeyTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 21, 0, 0, 0, TimeSpan.Zero);
    private const string OldDbPw = "old-ledger-password";
    private const string NewDbPw = "new-ledger-password";

    private static EventData Ev(string stream, string payload, string? correlation = null, string? causation = null, string? metadata = null) =>
        new() { StreamId = stream, Kind = "ledger.entry.v1", Payload = payload, SchemaVersion = 7, CorrelationId = correlation, CausationId = causation, Metadata = metadata };

    private static SqliteEventStore Open(string path, string? dbPassword, IKeyProvider chain, IKeyProvider payload, IPayloadCodec? codec = null, int minBytes = 256) =>
        new(new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path, Password = dbPassword, Pooling = false }),
            new ManualClock(Origin), new MonotonicIdGenerator(), payloadCodec: codec, compressionMinBytes: minBytes,
            chainKeyProvider: chain, payloadKeyProvider: payload);

    private static SqliteConnectionFactory Factory(string path, string? dbPassword) =>
        new(new SqliteDatabaseOptions { DataSource = path, Password = dbPassword, Pooling = false });

    // ---------------------------------------------------------------------------------------------------------
    // HAPPY PATH — the headline fidelity invariant
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Release")] // 16 s on the Mac, suite of 2026-11-09
    public async Task Rekey_produces_a_replay_identical_ledger_under_the_new_keys()
    {
        using var path = new TempDbPath();
        var oldVault = new TestKeyVault("old");
        var newVault = new TestKeyVault("new");
        var codec = new ZstdPayloadCodec();
        var bigCompressible = $$"""{"blob":"{{new string('a', 400)}}"}""";   // >64 bytes, compressible => codec 5

        IReadOnlyList<EventEnvelope> sourceEnvelopes;
        using (var store = Open(path.DbFile, OldDbPw, oldVault.NonRevocable(), oldVault.NonRevocable(), codec, minBytes: 64))
        {
            store.Append(Ev("alpha", """{"n":1}"""));
            store.Append(Ev("beta", """{"n":2}""", correlation: "run-7", causation: "seed", metadata: """{"tag":"x"}"""));
            store.Append(Ev("alpha", bigCompressible));                       // compressed-then-encrypted (codec 5)
            store.Append(Ev("gamma", """{"n":4}"""));
            sourceEnvelopes = store.ReadFrom(0);
        }

        // Prove we actually exercised the compressed-then-encrypted codec (5), not just verbatim-encrypted (4).
        SqliteRaw.ReadPayloadCodec(Factory(path.DbFile, OldDbPw), 3).Should().Be(5);

        var result = await SqliteEventStore.RekeyAsync(new SqliteRekeyRequest
        {
            Source = new SqliteDatabaseOptions { DataSource = path.DbFile, Password = OldDbPw },
            CurrentChainKeyProvider = oldVault.NonRevocable(),
            CurrentPayloadKeyProvider = oldVault.NonRevocable(),
            Target = new SqliteDatabaseOptions { DataSource = path.DbFile, Password = NewDbPw },
            NewChainKeyProvider = newVault.NonRevocable(),
            NewPayloadKeyProvider = newVault.NonRevocable(),
            PayloadCodec = codec,
            PriorKeyVersion = "v1",
            NewKeyVersion = "v2",
        }, new ManualClock(Origin), new MonotonicIdGenerator());

        result.Performed.Should().BeTrue();
        result.HeadSequence.Should().Be(4);
        result.EventCount.Should().Be(4);
        result.StreamKeysRewrapped.Should().Be(3, "alpha, beta and gamma each carry a wrapped per-stream key");
        result.PriorKeyVersion.Should().Be("v1");
        result.NewKeyVersion.Should().Be("v2");

        // The re-keyed ledger opens under the NEW keys, verifies, and replays byte-for-byte identically.
        using (var reopened = Open(path.DbFile, NewDbPw, newVault.NonRevocable(), newVault.NonRevocable(), codec, minBytes: 64))
        {
            reopened.VerifyIntegrity().IsValid.Should().BeTrue("the re-chained log must verify under the new chain key");
            reopened.ReadFrom(0).Should().Equal(sourceEnvelopes, "every envelope's identity and payload is preserved exactly");
        }

        // The OLD password no longer opens it — and the failure is actionable, never a raw vendor leak.
        var openOld = () => Open(path.DbFile, OldDbPw, oldVault.NonRevocable(), oldVault.NonRevocable(), codec, minBytes: 64);
        openOld.Should().Throw<InvalidOperationException>()
            .WithMessage("*Could not open the Metatron database*")
            .Which.Message.Should().NotContain("file is not a database");
    }

    [Fact]
    [Trait("Category", "Release")] // 13 s on the Mac, suite of 2026-11-09
    public async Task Rekey_of_a_kek_double_wrapped_ledger_round_trips_under_new_revocable_providers()
    {
        using var path = new TempDbPath();
        var oldVault = new TestKeyVault("old-rev");
        var newVault = new TestKeyVault("new-rev");

        IReadOnlyList<EventEnvelope> before;
        using (var store = Open(path.DbFile, OldDbPw, oldVault.Revocable(), oldVault.Revocable()))
        {
            store.Append(Ev("pii", """{"ssn":"123-45-6789"}"""));
            store.Append(Ev("pii", """{"ssn":"123-45-6789","note":"dup"}"""));
            before = store.ReadFrom(0);
        }

        // The scope is KEK-double-wrapped (wrap_codec 3) under the revocable provider before the re-key.
        SqliteRaw.ReadWrapCodec(Factory(path.DbFile, OldDbPw), "pii").Should().Be(3);

        var result = await SqliteEventStore.RekeyAsync(new SqliteRekeyRequest
        {
            Source = new SqliteDatabaseOptions { DataSource = path.DbFile, Password = OldDbPw },
            CurrentChainKeyProvider = oldVault.Revocable(),
            CurrentPayloadKeyProvider = oldVault.Revocable(),
            Target = new SqliteDatabaseOptions { DataSource = path.DbFile, Password = NewDbPw },
            NewChainKeyProvider = newVault.Revocable(),
            NewPayloadKeyProvider = newVault.Revocable(),
        }, new ManualClock(Origin), new MonotonicIdGenerator());

        result.Performed.Should().BeTrue();
        result.StreamKeysRewrapped.Should().Be(1);

        // Still KEK-double-wrapped (the new provider is revocable too) and still decodes to the originals.
        SqliteRaw.ReadWrapCodec(Factory(path.DbFile, NewDbPw), "pii").Should().Be(3);
        using var reopened = Open(path.DbFile, NewDbPw, newVault.Revocable(), newVault.Revocable());
        reopened.VerifyIntegrity().IsValid.Should().BeTrue();
        reopened.ReadFrom(0).Should().Equal(before);
    }

    // ---------------------------------------------------------------------------------------------------------
    // FAIL-CLOSED — a tampered or unopenable source aborts with NO target
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Rekey_aborts_when_a_payload_was_tampered_and_produces_no_target()
    {
        using var path = new TempDbPath();
        using var target = new TempDbPath();
        var oldVault = new TestKeyVault("old");
        var newVault = new TestKeyVault("new");

        using (var store = Open(path.DbFile, OldDbPw, oldVault.NonRevocable(), oldVault.NonRevocable()))
        {
            store.Append(Ev("s", """{"v":1}"""));
            store.Append(Ev("s", """{"v":2}"""));
        }

        // Flip a byte in the stored ciphertext of event 2 — the chain hashes stored bytes, so verify diverges there.
        var factory = Factory(path.DbFile, OldDbPw);
        SqliteRaw.WritePayloadBlob(factory, 2, Corrupt.FlipLastByte(SqliteRaw.ReadPayloadBlob(factory, 2)));

        var act = async () => await Rekey(path.DbFile, target.DbFile, oldVault, newVault);
        var thrown = await act.Should().ThrowAsync<LedgerRekeyAbortedException>();
        thrown.Which.Reason.Should().Be(RekeyAbortReason.SourceIntegrityFailed);
        thrown.Which.FirstDivergenceSequence.Should().Be(2);

        File.Exists(target.DbFile).Should().BeFalse("a tampered source produces NO target");
        File.Exists(target.DbFile + ".rekey.partial").Should().BeFalse("the working partial is discarded on abort");
    }

    [Fact]
    public async Task Rekey_aborts_when_a_chain_link_is_broken()
    {
        using var path = new TempDbPath();
        using var target = new TempDbPath();
        var oldVault = new TestKeyVault("old");
        var newVault = new TestKeyVault("new");

        using (var store = Open(path.DbFile, OldDbPw, oldVault.NonRevocable(), oldVault.NonRevocable()))
        {
            store.Append(Ev("s", """{"v":1}"""));
            store.Append(Ev("s", """{"v":2}"""));
            store.Append(Ev("s", """{"v":3}"""));
        }

        // Corrupt the stored chain hash of event 2 out of band — the chain walk diverges at 2.
        SqliteRaw.WriteChainHash(Factory(path.DbFile, OldDbPw), 2, RandomNumberGenerator.GetBytes(ChainHash.Length));

        var act = async () => await Rekey(path.DbFile, target.DbFile, oldVault, newVault);
        (await act.Should().ThrowAsync<LedgerRekeyAbortedException>())
            .Which.Reason.Should().Be(RekeyAbortReason.SourceIntegrityFailed);
        File.Exists(target.DbFile).Should().BeFalse();
    }

    [Fact]
    public async Task Rekey_aborts_when_the_head_anchor_was_removed()
    {
        using var path = new TempDbPath();
        using var target = new TempDbPath();
        var oldVault = new TestKeyVault("old");
        var newVault = new TestKeyVault("new");

        using (var store = Open(path.DbFile, OldDbPw, oldVault.NonRevocable(), oldVault.NonRevocable()))
        {
            store.Append(Ev("s", """{"v":1}"""));
            store.Append(Ev("s", """{"v":2}"""));
        }

        // Delete the tamper-evident head anchor (ADR-0025) — a non-empty log without it fails closed (tail-truncation laundering).
        SqliteRaw.Exec(Factory(path.DbFile, OldDbPw), "DELETE FROM chain_head;");

        var act = async () => await Rekey(path.DbFile, target.DbFile, oldVault, newVault);
        (await act.Should().ThrowAsync<LedgerRekeyAbortedException>())
            .Which.Reason.Should().Be(RekeyAbortReason.SourceIntegrityFailed);
        File.Exists(target.DbFile).Should().BeFalse();
    }

    [Fact]
    public async Task Rekey_with_a_wrong_current_password_fails_closed_without_leaking_a_vendor_error_and_never_writes_the_source()
    {
        using var path = new TempDbPath();
        using var target = new TempDbPath();
        var oldVault = new TestKeyVault("old");
        var newVault = new TestKeyVault("new");

        using (var store = Open(path.DbFile, OldDbPw, oldVault.NonRevocable(), oldVault.NonRevocable()))
            store.Append(Ev("s", """{"v":1}"""));

        var sourceBefore = SHA256.HashData(File.ReadAllBytes(path.DbFile));

        var act = async () => await SqliteEventStore.RekeyAsync(new SqliteRekeyRequest
        {
            Source = new SqliteDatabaseOptions { DataSource = path.DbFile, Password = "the-WRONG-password" },
            CurrentChainKeyProvider = oldVault.NonRevocable(),
            CurrentPayloadKeyProvider = oldVault.NonRevocable(),
            Target = new SqliteDatabaseOptions { DataSource = target.DbFile, Password = NewDbPw },
            NewChainKeyProvider = newVault.NonRevocable(),
            NewPayloadKeyProvider = newVault.NonRevocable(),
        }, new ManualClock(Origin), new MonotonicIdGenerator());

        var thrown = await act.Should().ThrowAsync<LedgerRekeyAbortedException>();
        thrown.Which.Reason.Should().Be(RekeyAbortReason.SourceUnopenable);
        thrown.Which.Message.Should().NotContain("file is not a database");
        var open = thrown.Which.InnerException.Should().BeOfType<StoreOpenException>().Which;
        open.Failure.Should().Be(StoreOpenFailure.NotADatabaseOrWrongKey);
        open.InnerException.Should().BeOfType<SqliteException>();

        File.Exists(target.DbFile).Should().BeFalse("a wrong-key open produces no target");
        SHA256.HashData(File.ReadAllBytes(path.DbFile)).Should().Equal(sourceBefore, "a failed re-key never writes the source file");
    }

    // ---------------------------------------------------------------------------------------------------------
    // SEMANTICS — shredding survives, re-runs are idempotent, replication still works
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_crypto_shredded_stream_stays_shredded_across_a_rekey()
    {
        using var path = new TempDbPath();
        var oldVault = new TestKeyVault("old");
        var newVault = new TestKeyVault("new");

        using (var store = Open(path.DbFile, OldDbPw, oldVault.NonRevocable(), oldVault.NonRevocable()))
        {
            store.Append(Ev("forget-me", """{"secret":"burn"}"""));
            store.Append(Ev("keep-me", """{"ok":true}"""));
            store.Maintenance.ShredStreamKey("forget-me");   // wrapped_key -> NULL tombstone
        }

        var result = await Rekey(path.DbFile, path.DbFile, oldVault, newVault);
        result.StreamKeysRewrapped.Should().Be(1, "only the live key is re-wrapped; the shredded NULL tombstone is skipped");

        using var reopened = Open(path.DbFile, NewDbPw, newVault.NonRevocable(), newVault.NonRevocable());
        reopened.VerifyIntegrity().IsValid.Should().BeTrue();
        var read = reopened.ReadFrom(0);
        read[0].Payload.Should().Be(ShreddedPayload.Json, "the shredded stream stays forgotten across the re-key");
        read[1].Payload.Should().Be("""{"ok":true}""");
    }

    [Fact]
    [Trait("Category", "Release")] // 10 s on the Mac, suite of 2026-11-09
    public async Task Rekey_re_run_on_an_already_rekeyed_ledger_is_an_idempotent_no_op()
    {
        using var path = new TempDbPath();
        var oldVault = new TestKeyVault("old");
        var newVault = new TestKeyVault("new");

        using (var store = Open(path.DbFile, OldDbPw, oldVault.NonRevocable(), oldVault.NonRevocable()))
        {
            store.Append(Ev("s", """{"v":1}"""));
            store.Append(Ev("s", """{"v":2}"""));
        }

        (await Rekey(path.DbFile, path.DbFile, oldVault, newVault)).Performed.Should().BeTrue();

        // Re-running the SAME request: the source no longer opens under the old keys but is already re-keyed.
        var second = await Rekey(path.DbFile, path.DbFile, oldVault, newVault);
        second.Performed.Should().BeFalse("a completed re-key re-run is a clean no-op");
        second.HeadSequence.Should().Be(2);
        second.EventCount.Should().Be(2);
    }

    [Fact]
    public async Task A_rekeyed_ledger_replicates_and_restores_under_the_new_password()
    {
        using var path = new TempDbPath();
        var replicaDir = Path.Combine(Path.GetTempPath(), "metatron-rekey-replica-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(replicaDir);
        var oldVault = new TestKeyVault("old");
        var newVault = new TestKeyVault("new");

        try
        {
            // ONE id generator across the build and the post-re-key append so event ids continue 1, 2, 3 instead of
            // a fresh generator restarting at 1 and colliding with an existing id (a test artifact, not a re-key concern).
            var ids = new MonotonicIdGenerator();
            using (var store = new SqliteEventStore(
                new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Password = OldDbPw, Pooling = false }),
                new ManualClock(Origin), ids, chainKeyProvider: oldVault.NonRevocable(), payloadKeyProvider: oldVault.NonRevocable()))
            {
                store.Append(Ev("s", """{"v":1}"""));
                store.Append(Ev("s", """{"v":2}"""));
            }

            (await Rekey(path.DbFile, path.DbFile, oldVault, newVault)).Performed.Should().BeTrue();

            // Replicate the RE-KEYED file under the new password, then restore it after wiping the local disk (ADR-0029/0053).
            var sink = new FileSystemReplicationSink(replicaDir);
            await using (var notifier = new EventNotifier())
            {
                using var store = new SqliteEventStore(
                    new SqliteConnectionFactory(new SqliteDatabaseOptions
                    { DataSource = path.DbFile, Password = NewDbPw, Pooling = false, ReplicationSink = sink }),
                    new ManualClock(Origin), ids,
                    notifier: notifier, chainKeyProvider: newVault.NonRevocable(), payloadKeyProvider: newVault.NonRevocable());
                store.Append(Ev("s", """{"v":3}"""));
            }

            foreach (var p in new[] { path.DbFile, path.DbFile + "-wal", path.DbFile + "-shm" })
                if (File.Exists(p))
                    File.Delete(p);

            (await SqliteEventStore.RestoreFromArchiveAsync(new SqliteDatabaseOptions
            { DataSource = path.DbFile, Password = NewDbPw, Pooling = false, ReplicationSink = sink }))
                .Should().BeTrue("the re-keyed file replicates a usable generation under the new password");

            using var reopened = Open(path.DbFile, NewDbPw, newVault.NonRevocable(), newVault.NonRevocable());
            reopened.VerifyIntegrity().IsValid.Should().BeTrue("the restored, re-keyed ledger still verifies");
            reopened.ReadFrom(0).Select(e => e.Payload).Should().Equal(
                ["""{"v":1}""", """{"v":2}""", """{"v":3}"""], "every event, pre- and post-re-key, restores under the new password");
        }
        finally
        {
            if (Directory.Exists(replicaDir))
                Directory.Delete(replicaDir, recursive: true);
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // The in-place decision must use real file identity, not a case-blind compare. Each filesystem case rule gets
    // its own test, so neither half depends on which machine runs the suite: the case-insensitive half is tagged
    // Platform=Windows (`scripts/test-full.cs --windows-only` runs it on Windows), the case-sensitive half runs on Linux.
    // ---------------------------------------------------------------------------------------------------------

    [SkippableFact]
    [Trait("Platform", "Windows")]
    public async Task Rekey_to_a_case_varied_target_path_on_a_case_insensitive_filesystem_is_an_in_place_rekey()
    {
        Skip.IfNot(FileIdentityTests.TempDirectoryIsCaseInsensitive(), "needs a case-insensitive filesystem for the temp directory");
        await RekeyToCaseVariedTarget(async (sourcePath, casedTarget, oldVault, newVault) =>
        {
            // Source and target are the SAME file, so this is a legitimate in-place re-key. It must succeed in place and
            // leave a ledger that verifies.
            var result = await Rekey(sourcePath, casedTarget, oldVault, newVault);
            result.Performed.Should().BeTrue("a case-varied path to the same file is a legitimate in-place re-key");
            using var reopened = Open(sourcePath, NewDbPw, newVault.NonRevocable(), newVault.NonRevocable());
            reopened.VerifyIntegrity().IsValid.Should().BeTrue("the in-place re-keyed ledger verifies under the new keys");
        });
    }

    [SkippableFact]
    public async Task Rekey_to_a_case_varied_target_path_on_a_case_sensitive_filesystem_never_destroys_the_distinct_file()
    {
        Skip.If(FileIdentityTests.TempDirectoryIsCaseInsensitive(), "needs a case-sensitive filesystem for the temp directory");
        await RekeyToCaseVariedTarget(async (sourcePath, casedTarget, oldVault, newVault) =>
        {
            // Source and target are DISTINCT files. A case-blind compare would call this "in place", skip the
            // anti-clobber guard and File.Replace (destroy) the unrelated target: plant one there and prove the re-key
            // refuses to overwrite it.
            var unrelated = RandomNumberGenerator.GetBytes(2048);
            File.WriteAllBytes(casedTarget, unrelated);

            var act = async () => await Rekey(sourcePath, casedTarget, oldVault, newVault);
            await act.Should().ThrowAsync<InvalidOperationException>(
                "a distinct existing target that is not a completed re-key of THIS source must never be overwritten");

            File.ReadAllBytes(casedTarget).Should().Equal(unrelated, "the unrelated target survives byte-for-byte");
        });
    }

    // Seeds a two-event ledger at a fresh path, runs `rekey` against the same path with its file name upper-cased, and
    // removes both paths and every re-key sidecar afterwards.
    private static async Task RekeyToCaseVariedTarget(Func<string, string, TestKeyVault, TestKeyVault, Task> rekey)
    {
        var dir = Path.GetTempPath();
        var stem = "metatron-rekey-case-" + Guid.NewGuid().ToString("N");
        var sourcePath = Path.Combine(dir, stem + ".db");
        var casedTarget = Path.Combine(dir, stem.ToUpperInvariant() + ".DB");
        var oldVault = new TestKeyVault("old");
        var newVault = new TestKeyVault("new");

        try
        {
            using (var store = Open(sourcePath, OldDbPw, oldVault.NonRevocable(), oldVault.NonRevocable()))
            {
                store.Append(Ev("s", """{"v":1}"""));
                store.Append(Ev("s", """{"v":2}"""));
            }

            await rekey(sourcePath, casedTarget, oldVault, newVault);
        }
        finally
        {
            foreach (var p in new[] { sourcePath, casedTarget })
                foreach (var suffix in new[] { "", "-wal", "-shm", ".rekey.partial", ".rekey.lock", ".rekey.bak" })
                    if (File.Exists(p + suffix))
                        File.Delete(p + suffix);
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // ELEGANT ERRORS / EDGES
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_correctly_keyed_abort_leaves_the_source_logical_content_unchanged()
    {
        using var path = new TempDbPath();
        using var target = new TempDbPath();
        var oldVault = new TestKeyVault("old");
        var newVault = new TestKeyVault("new");

        using (var store = Open(path.DbFile, OldDbPw, oldVault.NonRevocable(), oldVault.NonRevocable()))
        {
            store.Append(Ev("s", """{"v":1}"""));
            store.Append(Ev("s", """{"v":2}"""));
            store.Append(Ev("s", """{"v":3}"""));
        }

        // Break a chain link, snapshot the source's logical state (events' chain hashes + head anchor), then abort.
        SqliteRaw.WriteChainHash(Factory(path.DbFile, OldDbPw), 2, RandomNumberGenerator.GetBytes(ChainHash.Length));
        var before = SqliteRaw.LogicalStateChecksum(Factory(path.DbFile, OldDbPw));

        var act = async () => await Rekey(path.DbFile, target.DbFile, oldVault, newVault);
        await act.Should().ThrowAsync<LedgerRekeyAbortedException>();

        // The correctly-keyed source was opened (WAL) and closed by the verify step, but its LOGICAL content — the
        // events and the head anchor the chain is built over — is unchanged.
        SqliteRaw.LogicalStateChecksum(Factory(path.DbFile, OldDbPw)).Should().Be(before);
        File.Exists(target.DbFile).Should().BeFalse();
    }

    [Fact]
    public async Task Rekey_creates_a_missing_target_directory_instead_of_leaking_a_raw_error()
    {
        using var path = new TempDbPath();
        var oldVault = new TestKeyVault("old");
        var newVault = new TestKeyVault("new");
        var root = Path.Combine(Path.GetTempPath(), "metatron-rekey-" + Guid.NewGuid().ToString("N"));
        var targetFile = Path.Combine(root, "nested", "ledger.db");

        try
        {
            using (var store = Open(path.DbFile, OldDbPw, oldVault.NonRevocable(), oldVault.NonRevocable()))
                store.Append(Ev("s", """{"v":1}"""));

            Directory.Exists(Path.GetDirectoryName(targetFile)!).Should().BeFalse();
            (await Rekey(path.DbFile, targetFile, oldVault, newVault)).Performed.Should().BeTrue();
            File.Exists(targetFile).Should().BeTrue("the missing target directory is created, not a raw SQLITE_CANTOPEN leak");

            using var reopened = Open(targetFile, NewDbPw, newVault.NonRevocable(), newVault.NonRevocable());
            reopened.VerifyIntegrity().IsValid.Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Rekey_refuses_asymmetric_payload_providers_up_front()
    {
        using var path = new TempDbPath();
        using var target = new TempDbPath();
        var oldVault = new TestKeyVault("old");
        var newVault = new TestKeyVault("new");

        using (var store = Open(path.DbFile, OldDbPw, oldVault.NonRevocable(), oldVault.NonRevocable()))
            store.Append(Ev("s", """{"v":1}"""));

        // Only the CURRENT payload provider supplied (new omitted) — refused at preflight, before any backup/rekey work.
        var act = async () => await SqliteEventStore.RekeyAsync(new SqliteRekeyRequest
        {
            Source = new SqliteDatabaseOptions { DataSource = path.DbFile, Password = OldDbPw },
            CurrentChainKeyProvider = oldVault.NonRevocable(),
            CurrentPayloadKeyProvider = oldVault.NonRevocable(),
            Target = new SqliteDatabaseOptions { DataSource = target.DbFile, Password = NewDbPw },
            NewChainKeyProvider = newVault.NonRevocable(),
            NewPayloadKeyProvider = null,
        }, new ManualClock(Origin), new MonotonicIdGenerator());

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*BOTH CurrentPayloadKeyProvider and NewPayloadKeyProvider*");
        File.Exists(target.DbFile + ".rekey.partial").Should().BeFalse();
    }

    [Fact]
    public async Task Rekey_refuses_a_nonexistent_source_instead_of_silently_creating_an_empty_ledger()
    {
        // A mistyped source path during a breach response. The source connection factory opens ReadWriteCreate,
        // so without the preflight guard this SILENTLY creates a fresh 0-event ledger, verifies it (an empty log
        // is valid), and returns Performed=true — a green "re-key succeeded" while the real leaked ledger is
        // untouched. Re-key must fail closed instead.
        using var missingSource = new TempDbPath();   // allocated but never created — the mistyped path
        using var target = new TempDbPath();
        var oldVault = new TestKeyVault("old");
        var newVault = new TestKeyVault("new");

        var act = async () => await Rekey(missingSource.DbFile, target.DbFile, oldVault, newVault);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*does not exist*");
        File.Exists(missingSource.DbFile).Should().BeFalse("re-key must never CREATE the source it was asked to rotate");
        File.Exists(target.DbFile).Should().BeFalse("no target is produced when the source is missing");
    }

    [Fact]
    [Trait("Category", "Release")] // 10 s on the Mac, suite of 2026-11-09
    public async Task Rekey_sweeps_a_stale_backup_and_leaves_no_old_password_copy()
    {
        // An in-place re-key of a LEAKED password must not leave a byte-complete copy of the
        // ledger under that old password. Place() passes a NULL File.Replace backup (the `.rekey.bak` old-key
        // copy is never created), and re-key start sweeps a stale one that an interrupted run left behind. This test
        // guards the observable INVARIANT (no residue after success; a planted stale backup is swept; the re-keyed
        // ledger still opens under the new keys). The crash-window itself — File.Replace succeeds, then the process
        // dies before the best-effort delete — is not deterministically reproducible through the public surface;
        // the null backup eliminates that window structurally rather than papering over it.
        using var path = new TempDbPath();
        var oldVault = new TestKeyVault("old");
        var newVault = new TestKeyVault("new");

        using (var store = Open(path.DbFile, OldDbPw, oldVault.NonRevocable(), oldVault.NonRevocable()))
            store.Append(Ev("s", """{"v":1}"""));

        // Residue a crashed OLD-version re-key would have left: an old-password backup beside the ledger.
        var stalePath = Path.GetFullPath(path.DbFile) + ".rekey.bak";
        await File.WriteAllTextAsync(stalePath, "stale-old-password-copy");

        var result = await Rekey(path.DbFile, path.DbFile, oldVault, newVault);

        result.Performed.Should().BeTrue();
        File.Exists(stalePath).Should().BeFalse("a stale .rekey.bak (old-password residue) is swept at re-key start");
        File.Exists(path.DbFile + ".rekey.bak").Should().BeFalse("re-key must never leave an old-password backup copy");

        using var reopened = Open(path.DbFile, NewDbPw, newVault.NonRevocable(), newVault.NonRevocable());
        reopened.VerifyIntegrity().IsValid.Should().BeTrue("the ledger re-keyed correctly and opens under the new keys");
    }

    [Fact]
    public async Task Rekey_refuses_a_silent_keyed_to_unkeyed_chain_downgrade_unless_opted_in()
    {
        // A keyed source (CurrentChainKeyProvider supplied) with a null NewChainKeyProvider
        // would silently re-chain UNKEYED — a row-editing writer could then recompute the chain, weakening the
        // tamper-evidence a re-key exists to protect. It must refuse unless AllowUnkeyedChain is explicitly set,
        // exactly like the sibling at-rest and payload downgrades already do.
        using var path = new TempDbPath();
        using var target = new TempDbPath();
        var oldVault = new TestKeyVault("old");

        using (var store = Open(path.DbFile, OldDbPw, oldVault.NonRevocable(), oldVault.NonRevocable()))
            store.Append(Ev("s", """{"v":1}"""));

        SqliteRekeyRequest Downgrade(bool allow) => new()
        {
            Source = new SqliteDatabaseOptions { DataSource = path.DbFile, Password = OldDbPw },
            CurrentChainKeyProvider = oldVault.NonRevocable(),
            CurrentPayloadKeyProvider = oldVault.NonRevocable(),
            Target = new SqliteDatabaseOptions { DataSource = target.DbFile, Password = NewDbPw },
            NewChainKeyProvider = null,   // the silent downgrade
            NewPayloadKeyProvider = oldVault.NonRevocable(),
            AllowUnkeyedChain = allow,
        };

        // Without the opt-in: refused, and no target is produced.
        var act = async () => await SqliteEventStore.RekeyAsync(Downgrade(allow: false), new ManualClock(Origin), new MonotonicIdGenerator());
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*DOWNGRADE a keyed*");
        File.Exists(target.DbFile).Should().BeFalse("a refused downgrade produces no target");

        // With the deliberate opt-in: the downgrade proceeds and the re-keyed target is produced.
        var result = await SqliteEventStore.RekeyAsync(Downgrade(allow: true), new ManualClock(Origin), new MonotonicIdGenerator());
        result.Performed.Should().BeTrue("an explicitly-accepted unkeyed re-key still runs");
        File.Exists(target.DbFile).Should().BeTrue("the deliberate downgrade produces the re-keyed target");
    }

    [Fact]
    public async Task Rekey_re_run_to_the_same_distinct_target_is_an_idempotent_no_op()
    {
        // The identity-match no-op still holds: re-running the exact same distinct-target
        // re-key finds the target already carrying the source's events under the new keys and returns no-op.
        using var source = new TempDbPath();
        using var target = new TempDbPath();
        var oldVault = new TestKeyVault("old");
        var newVault = new TestKeyVault("new");

        using (var s = Open(source.DbFile, OldDbPw, oldVault.NonRevocable(), oldVault.NonRevocable()))
            s.Append(Ev("s", """{"v":1}"""));

        var first = await Rekey(source.DbFile, target.DbFile, oldVault, newVault);
        first.Performed.Should().BeTrue("the first re-key builds the target");

        var second = await Rekey(source.DbFile, target.DbFile, oldVault, newVault);
        second.Performed.Should().BeFalse("re-running the identical re-key is an idempotent no-op");
    }

    [Fact]
    public async Task Rekey_refuses_a_distinct_target_that_opens_under_new_keys_but_differs_from_the_source()
    {
        // The distinct-target no-op must require the target to carry the SAME events as the
        // source, not merely open under the new keys. A typo'd target onto an unrelated ledger sealed under the same
        // new password must REFUSE — else re-key reports false success and an operator may delete the still-leaked
        // source believing the target is current.
        using var source = new TempDbPath();
        using var target = new TempDbPath();
        var oldVault = new TestKeyVault("old");
        var newVault = new TestKeyVault("new");

        using (var s = Open(source.DbFile, OldDbPw, oldVault.NonRevocable(), oldVault.NonRevocable()))
            s.Append(Ev("s", """{"v":1}"""));

        // A DIFFERENT ledger already sits at the target path, sealed under the NEW keys (so it opens under them).
        using (var other = Open(target.DbFile, NewDbPw, newVault.NonRevocable(), newVault.NonRevocable()))
            other.Append(Ev("other", """{"different":true}"""));

        var act = async () => await Rekey(source.DbFile, target.DbFile, oldVault, newVault);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*is not a completed re-key of THIS*");
    }

    [Fact]
    public async Task Rekey_refuses_to_encrypt_a_currently_unencrypted_ledger()
    {
        using var path = new TempDbPath();
        using var target = new TempDbPath();
        var newVault = new TestKeyVault("new");

        using (var store = new SqliteEventStore(
            new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true }),
            new ManualClock(Origin), new MonotonicIdGenerator()))
            store.Append(Ev("s", """{"v":1}"""));

        var act = async () => await SqliteEventStore.RekeyAsync(new SqliteRekeyRequest
        {
            Source = new SqliteDatabaseOptions { DataSource = path.DbFile, AllowUnencryptedAtRest = true },
            Target = new SqliteDatabaseOptions { DataSource = target.DbFile, Password = NewDbPw },
            NewChainKeyProvider = newVault.NonRevocable(),
        }, new ManualClock(Origin), new MonotonicIdGenerator());

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*cannot ENCRYPT a currently-unencrypted ledger*");
    }

    [Fact]
    public async Task A_concurrent_rekey_is_rejected_by_the_single_flight_lock()
    {
        using var path = new TempDbPath();
        var oldVault = new TestKeyVault("old");
        var newVault = new TestKeyVault("new");

        using (var store = Open(path.DbFile, OldDbPw, oldVault.NonRevocable(), oldVault.NonRevocable()))
            store.Append(Ev("s", """{"v":1}"""));

        // Hold the single-flight lock to simulate an in-progress re-key on the same (in-place) target.
        var lockPath = Path.GetFullPath(path.DbFile) + ".rekey.lock";
        using var held = new FileStream(lockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

        var act = async () => await Rekey(path.DbFile, path.DbFile, oldVault, newVault);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*re-key is already in progress*");
    }

    // ---------------------------------------------------------------------------------------------------------

    private static Task<SqliteRekeyResult> Rekey(string sourcePath, string targetPath, TestKeyVault oldVault, TestKeyVault newVault) =>
        SqliteEventStore.RekeyAsync(new SqliteRekeyRequest
        {
            Source = new SqliteDatabaseOptions { DataSource = sourcePath, Password = OldDbPw },
            CurrentChainKeyProvider = oldVault.NonRevocable(),
            CurrentPayloadKeyProvider = oldVault.NonRevocable(),
            Target = new SqliteDatabaseOptions { DataSource = targetPath, Password = NewDbPw },
            NewChainKeyProvider = newVault.NonRevocable(),
            NewPayloadKeyProvider = newVault.NonRevocable(),
        }, new ManualClock(Origin), new MonotonicIdGenerator());
}
