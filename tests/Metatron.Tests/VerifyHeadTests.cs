using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The O(1) head-anchor check (Metatron ADR-0025): <see cref="SqliteEventStore.VerifyHead"/> reads only the
/// committed head row + the head anchor and confirms the anchor still names the actual head. These cases pin
/// the must-haves: a clean log verifies (keyed AND unkeyed) and exposes the watermark; a truncated,
/// regressed, rewritten, or anchor-deleted tail fails closed with the precise <see cref="HeadIntegrityStatus"/>;
/// an empty log is vacuously intact; and <see cref="SqliteEventStore.ChainHashAt"/> agrees with the head hash.
/// Tampering is applied OUT OF BAND through a raw connection (the "different tool rewrites a row" attack), the
/// only way to reach a state the store's own append path forbids.
/// </summary>
public sealed class VerifyHeadTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(string stream, int i) => new()
    {
        StreamId = stream,
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{i}}}""",
        SchemaVersion = 1,
        CorrelationId = i % 2 == 0 ? "run-" + i : null,
    };

    // A keyed file-backed store (encrypted) reusing the test passphrase + deterministic chain key.
    private static (TempDbPath Path, SqliteConnectionFactory Factory, SqliteEventStore Store) KeyedStore()
    {
        var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Password = "chain", Pooling = false });
        var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: new InMemoryKeyProvider());
        return (path, factory, store);
    }

    // An unkeyed file-backed store (plaintext-at-rest opt-in), so a raw connection can read/rewrite rows.
    private static (TempDbPath Path, SqliteConnectionFactory Factory, SqliteEventStore Store) UnkeyedStore()
    {
        var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
        var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        return (path, factory, store);
    }

    // --- clean log, keyed AND unkeyed -------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void VerifyHead_on_a_clean_log_is_intact_and_exposes_the_head_watermark(bool keyed)
    {
        var (path, factory, store) = keyed ? KeyedStore() : UnkeyedStore();
        using var _ = path;
        using (store)
        {
            for (var i = 1; i <= 5; i++)
                store.Append(Data("s", i));

            var head = store.VerifyHead();

            head.IsIntact.Should().BeTrue();
            head.Status.Should().Be(HeadIntegrityStatus.Intact);
            head.Failure.Should().BeNull("an intact head carries no fault message");

            // The watermark is the ACTUAL head: its sequence == LastSequence, its hash == the stored head hash.
            head.HeadSequence.Should().Be(store.LastSequence).And.Be(5);
            head.HeadChainHash.Should().NotBeNull();
            head.HeadChainHash.Should().Equal(store.ChainHashAt(5), "the watermark hash is the stored head row's chain hash");

            // The committed anchor row records exactly this head sequence (the O(1) check's only inputs agree).
            SqliteRaw.ReadHeadAnchor(factory).Sequence.Should().Be(5);
        }
    }

    [Fact]
    public void VerifyHead_returns_a_defensive_copy_of_the_head_hash_each_call()
    {
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        temp.Store.Append(Data("s", 1));

        var first = temp.Store.VerifyHead().HeadChainHash!;
        var second = temp.Store.VerifyHead().HeadChainHash!;
        first.Should().NotBeSameAs(second, "each read returns a fresh array, never the store's buffer");
        first.Should().Equal(second, "but the value is stable for a fixed head");

        // Mutating the returned copy must not corrupt a later read (proves it is not the live buffer).
        first[0] ^= 0xFF;
        temp.Store.VerifyHead().HeadChainHash.Should().Equal(second);
    }

    // --- tail truncation, reading only the head/anchor --------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void VerifyHead_detects_tail_truncation_even_though_the_surviving_prefix_still_chains(bool keyed)
    {
        var (path, factory, store) = keyed ? KeyedStore() : UnkeyedStore();
        using var _ = path;
        using (store)
        {
            for (var i = 1; i <= 6; i++)
                store.Append(Data("s", i));
            store.VerifyHead().IsIntact.Should().BeTrue();

            // Drop the two newest rows out of band. The surviving rows still chain internally — a sub-range walk
            // that does NOT reach the new head (1..3, below the truncated head 4, so the head-anchor check is
            // skipped) recomputes cleanly. That is the blind spot the backward chain alone has, which the head
            // anchor exists to close: only the anchor — still recording seq 6 — exposes the dropped tail.
            SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence > 4;");
            store.VerifyIntegrity(fromSequence: 1, toSequence: 3).IsValid.Should().BeTrue("the surviving prefix still chains");

            var head = store.VerifyHead();
            head.IsIntact.Should().BeFalse();
            head.Status.Should().Be(HeadIntegrityStatus.TailTruncated);
            head.HeadSequence.Should().Be(4, "the watermark reports the ACTUAL (truncated) head");
            head.Failure.Should().Be(
                "Log head was truncated or altered: recorded head sequence 6, found 4: "
                + "the newest events were dropped or the head was rewritten outside a sanctioned append.");
        }
    }

    [Fact]
    public void VerifyHead_detects_a_full_truncation_to_empty_where_the_anchor_still_records_the_old_head()
    {
        var (path, factory, store) = UnkeyedStore();
        using var _ = path;
        using (store)
        {
            for (var i = 1; i <= 4; i++)
                store.Append(Data("s", i));

            // Delete every row but leave the anchor row untouched (it still claims seq 4). actualMax 0 < 4.
            SqliteRaw.Exec(factory, "DELETE FROM events;");

            var head = store.VerifyHead();
            head.IsIntact.Should().BeFalse("the anchor records seq 4 but the events table is empty");
            head.Status.Should().Be(HeadIntegrityStatus.TailTruncated);
            head.HeadSequence.Should().Be(0);
        }
    }

    // --- head regression / anchor rollback -------------------------------------------------

    [Fact]
    public void VerifyHead_detects_an_anchor_rolled_back_to_an_earlier_sequence()
    {
        var (path, factory, store) = KeyedStore();
        using var _ = path;
        using (store)
        {
            for (var i = 1; i <= 5; i++)
                store.Append(Data("s", i));

            // Roll the committed anchor back to the genuine anchor the writer committed at seq 3, while the events
            // table still holds 5 rows: actualMax 5 > anchor.Sequence 3 => the anchor regressed.
            store.VerifyHead().HeadSequence.Should().Be(5, "precondition: the head is seq 5");

            // Recompute the seq-3 anchor the way the writer would have, using the seq-3 stored hash.
            var seq3Hash = store.ChainHashAt(3)!;
            var key = new InMemoryKeyProvider().GetOrCreateKey(SqliteEventStore.ChainKeyName, ChainHash.Length);
            var rolledBackAnchor = ChainHash.ComputeHeadAnchor(key, 3, seq3Hash);
            SqliteRaw.WriteHeadAnchor(factory, headSequence: 3, anchor: rolledBackAnchor);

            var head = store.VerifyHead();
            head.IsIntact.Should().BeFalse("the anchor names seq 3 but the actual head is seq 5");
            // actualMax (5) > anchor.Sequence (3): not a truncation — the anchor was rolled back / the head moved past it.
            head.Status.Should().Be(HeadIntegrityStatus.AnchorMismatch);
            head.HeadSequence.Should().Be(5);
        }
    }

    // --- head rewrite / anchor tamper ------------------------------------------------------

    [Fact]
    public void VerifyHead_detects_a_head_rows_chain_hash_rewritten_out_of_band()
    {
        var (path, factory, store) = KeyedStore();
        using var _ = path;
        using (store)
        {
            for (var i = 1; i <= 4; i++)
                store.Append(Data("s", i));

            // Rewrite the head row's stored chain_hash. The anchor was committed over the REAL head hash, so
            // recomputing the anchor from the altered head no longer matches the stored anchor.
            SqliteRaw.Exec(factory, "UPDATE events SET chain_hash = zeroblob(32) WHERE sequence = 4;");

            var head = store.VerifyHead();
            head.IsIntact.Should().BeFalse("the head row's chain hash was altered out of band");
            head.Status.Should().Be(HeadIntegrityStatus.AnchorMismatch, "same sequence, different MAC");
            head.HeadSequence.Should().Be(4);
        }
    }

    [Fact]
    public void VerifyHead_detects_a_flipped_byte_in_the_anchor_blob()
    {
        var (path, factory, store) = KeyedStore();
        using var _ = path;
        using (store)
        {
            for (var i = 1; i <= 4; i++)
                store.Append(Data("s", i));

            // Flip one byte of the committed anchor MAC; the head row is untouched, so recomputing the anchor
            // from the real head yields the original value, which no longer equals the tampered stored blob.
            var anchor = SqliteRaw.ReadHeadAnchor(factory);
            SqliteRaw.WriteHeadAnchorBlob(factory, Corrupt.FlipByteAt(anchor.Anchor, 0));

            var head = store.VerifyHead();
            head.IsIntact.Should().BeFalse("the stored anchor MAC was altered out of band");
            head.Status.Should().Be(HeadIntegrityStatus.AnchorMismatch);
            head.HeadSequence.Should().Be(4);
        }
    }

    // --- missing anchor on a non-empty log (fail-closed, never green) ----------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_head_hash_of_the_wrong_length_is_reported_as_tampering_by_both_verifiers(bool keyedChain)
    {
        // A chain hash is always ChainHash.Length bytes, so a hash of any other length can only come from a write
        // outside the store: it is tampering, and both verifiers must report it as a failed check, never throw a
        // usage error.
        var (path, factory, store) = keyedChain ? KeyedStore() : UnkeyedStore();
        using var _ = path;
        using (store)
        {
            for (var i = 1; i <= 3; i++)
                store.Append(Data("s", i));

            // A two-byte chain hash on the head row: the shape of a truncated or hand-edited row.
            SqliteRaw.Exec(factory, "UPDATE events SET chain_hash = x'0102' WHERE sequence = 3;");

            var head = store.VerifyHead();
            head.IsIntact.Should().BeFalse("a damaged head row is tampering, not a usage error");
            head.Status.Should().Be(HeadIntegrityStatus.AnchorMismatch);
            head.HeadSequence.Should().Be(3);
            // Recorded and found sequences are equal, so the sentence names a rewrite or another chain key or mode,
            // never dropped events.
            head.Failure.Should().Contain(head.HeadSequence.ToString(System.Globalization.CultureInfo.InvariantCulture));
            head.Failure.Should().Contain("rewritten");
            head.Failure.Should().Contain("different chain key or mode");
            head.Failure.Should().NotContain("dropped");

            var walk = store.VerifyIntegrity();
            walk.IsValid.Should().BeFalse();
            walk.FirstDivergenceSequence.Should().Be(3);
        }
    }

    [Fact]
    public void VerifyHead_fails_closed_when_a_non_empty_log_loses_its_anchor_row()
    {
        var (path, factory, store) = UnkeyedStore();
        using var _ = path;
        using (store)
        {
            for (var i = 1; i <= 5; i++)
                store.Append(Data("s", i));

            // Delete the single anchor row (the launder-a-truncation move). The events still hold 5 rows, so
            // this is NOT an empty log — a missing anchor on a non-empty log is the never-green NoAnchor state.
            SqliteRaw.Exec(factory, "DELETE FROM chain_head;");

            var head = store.VerifyHead();
            head.IsIntact.Should().BeFalse();
            head.Status.Should().Be(HeadIntegrityStatus.NoAnchor, "a non-empty log without an anchor is no longer tail-protected");
            head.HeadSequence.Should().Be(5, "the actual head is still reported");
            head.HeadChainHash.Should().Equal(store.ChainHashAt(5), "the watermark hash is still surfaced for diagnostics");
            head.Failure.Should().Contain("Head anchor missing on a non-empty log (head sequence 5)").And.Contain("RechainLog");
            head.Failure.Should().NotContain("removed out of band").And.NotContain("ADR-",
                "the sentence names neither a cause the file cannot show nor a design record the reader does not have");
        }
    }

    // --- empty log ------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void VerifyHead_on_an_empty_log_is_vacuously_intact(bool keyed)
    {
        var (path, _, store) = keyed ? KeyedStore() : UnkeyedStore();
        using var _p = path;
        using (store)
        {
            var head = store.VerifyHead();

            head.IsIntact.Should().BeTrue("an empty log has no head to protect");
            head.Status.Should().Be(HeadIntegrityStatus.Empty);
            head.HeadSequence.Should().Be(0);
            head.HeadChainHash.Should().BeNull("no head, no watermark hash");
            head.Failure.Should().BeNull();
        }
    }

    [Fact]
    public void VerifyHead_reports_a_log_emptied_by_a_sanctioned_truncation_as_empty_and_intact()
    {
        // A log emptied through the SANCTIONED door (TruncateBelow past the head) re-anchors at seq 0 / genesis,
        // so VerifyHead reports Empty — not a false TailTruncated. Distinguishes legitimate emptying from a raw
        // DELETE that leaves a stale anchor (covered above).
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        for (var i = 1; i <= 3; i++)
            temp.Store.Append(Data("s", i));

        temp.Store.Maintenance.TruncateBelow(keepFromSequence: 4, coveredThroughSequence: 3);

        var head = temp.Store.VerifyHead();
        head.IsIntact.Should().BeTrue("a sanctioned full truncation re-anchors at genesis");
        head.Status.Should().Be(HeadIntegrityStatus.Empty);
        head.HeadSequence.Should().Be(0);
        head.HeadChainHash.Should().BeNull();
    }

    // --- ChainHashAt -----------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Release")] // 12 s on the Mac, suite of 2026-11-09
    public void ChainHashAt_returns_the_stored_hash_per_sequence_and_null_outside_the_log()
    {
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        for (var i = 1; i <= 4; i++)
            temp.Store.Append(Data("s", i));

        // Null below the log (sequence 0) and beyond the head.
        temp.Store.ChainHashAt(0).Should().BeNull("sequence 0 predates the 1-based log");
        temp.Store.ChainHashAt(5).Should().BeNull("there is no row beyond the head");
        temp.Store.ChainHashAt(long.MaxValue).Should().BeNull();

        // Each in-range sequence returns a non-null 32-byte hash, all distinct (the chain links forward).
        var hashes = Enumerable.Range(1, 4).Select(i => temp.Store.ChainHashAt(i)!).ToList();
        hashes.Should().OnlyContain(h => h.Length == ChainHash.Length);
        hashes.Select(Convert.ToHexString).Should().OnlyHaveUniqueItems("each row chains from its predecessor");

        // The head's value equals VerifyHead's watermark hash.
        temp.Store.ChainHashAt(4).Should().Equal(temp.Store.VerifyHead().HeadChainHash);

        // Defensive copy: mutating the returned array cannot corrupt a later read.
        var copy = temp.Store.ChainHashAt(2)!;
        copy[0] ^= 0xFF;
        temp.Store.ChainHashAt(2).Should().Equal(hashes[1], "ChainHashAt returns a fresh array each call");
    }

    [Fact]
    public void ChainHashAt_returns_null_for_a_pre_chain_row_and_a_gap()
    {
        var (path, factory, store) = UnkeyedStore();
        using var _ = path;
        using (store)
        {
            // A pre-chain prefix (a row with no chain hash, as a log written before the chain existed), then chained appends.
            SqliteRaw.InsertPreChainRows(factory, 1);
            store.Append(Data("s", 1)); // sequence 2

            store.ChainHashAt(1).Should().BeNull("a pre-chain row has a NULL chain hash");
            store.ChainHashAt(2).Should().NotBeNull("the appended row is chained");

            // Manufacture a gap: NULL out the chained row's hash; ChainHashAt reports null for that pruned cell.
            SqliteRaw.Exec(factory, "UPDATE events SET chain_hash = NULL WHERE sequence = 2;");
            store.ChainHashAt(2).Should().BeNull("a row whose hash was pruned reads as null");
        }
    }

    // --- crash-atomic head-anchor adoption (ADR-0025) ------------------------

    // user_version after migration #7 (the crypto-shredding key table) — the schema before the head anchor existed.
    private static readonly int PreAnchorUserVersion = SqliteEventStore.HeadAnchorMigrationVersion - 1;

    // Build a FAITHFUL non-empty pre-anchor (pre-migration-#8) database in-place at dbFile: append 5 chained
    // events through a temporary FULL-schema store (so the event rows carry real, store-computed ADR-0017 chain
    // hashes, never a hand-rolled duplicate), then REWIND the file to the exact pre-anchor shape by structurally
    // undoing every migration from the head anchor's on (the tables, columns and indexes each added) and resetting
    // user_version to the one before the anchor. The event ROWS are untouched by all of this, so the result is
    // byte-faithful to a genuine pre-anchor log, and re-migration on the next open re-runs those migrations cleanly
    // with no table or column collisions.
    // `chainKey`, when given, chains the five events under that key instead of unkeyed.
    internal static void SeedFiveEventsAndRewindToPreAnchor(string dbFile, IKeyProvider? chainKey = null)
    {
        var fullFactory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbFile, Pooling = false, AllowUnencryptedAtRest = true });
        using (var seed = new SqliteEventStore(fullFactory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: chainKey))
            for (var i = 1; i <= 5; i++)
                seed.Append(Data("s", i));

        // Undo every migration from the head anchor's on, structurally, so the schema is exactly what the migration
        // before the anchor leaves (DROP COLUMN needs SQLite >= 3.35; the SQLite3MC bundle carries 3.53). Reverse
        // order of addition.
        SqliteRaw.Exec(fullFactory, "DROP TABLE stream_floors;");                                         // undo #14 (the stream floor table)
        SqliteRaw.Exec(fullFactory, "DROP TABLE chain_rechain;");                                         // undo #13 (the re-chain marker table)
        SqliteRaw.Exec(fullFactory, "ALTER TABLE snapshots DROP COLUMN state_version;");                 // undo #12
        SqliteRaw.Exec(fullFactory, "DROP INDEX ux_events_stream_idempotency;");                          // undo #11 (index)
        SqliteRaw.Exec(fullFactory, "ALTER TABLE events DROP COLUMN idempotency_key;");                   // undo #11 (column)
        SqliteRaw.Exec(fullFactory, "DROP INDEX ix_events_correlation;");                                 // undo #10
        SqliteRaw.Exec(fullFactory, "ALTER TABLE stream_keys DROP COLUMN wrap_codec;");                   // undo #9
        SqliteRaw.Exec(fullFactory, "DROP TABLE chain_head;");                                            // undo #8 (the head-anchor table)
        SqliteRaw.Exec(fullFactory, $"PRAGMA user_version = {PreAnchorUserVersion};");
    }

    [Fact]
    [Trait("Category", "Release")] // 11 s on the Mac, suite of 2026-11-09
    public void Adopting_a_non_empty_pre_anchor_log_comes_up_healthy_and_anchored()
    {
        // The ADR-0025 adoption happy path: a real pre-anchor (no head-anchor) non-empty log is opened by the
        // current store. Migration #8 creates chain_head AND seeds the anchor in ONE transaction, so the reopened
        // store is HEALTHY and tail-protected — not falsely NoAnchor/tampered.
        using var path = new TempDbPath();
        SeedFiveEventsAndRewindToPreAnchor(path.DbFile);
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });

        SqliteRaw.ReadUserVersion(factory).Should().Be(PreAnchorUserVersion, "the DB is now the pre-anchor schema");
        SqliteRaw.TableExists(factory, "chain_head").Should().BeFalse("a pre-anchor log carries no head-anchor table");

        using var adopted = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());

        var head = adopted.VerifyHead();
        head.IsIntact.Should().BeTrue("migration #8 adopts the head anchor on a non-empty pre-anchor log");
        head.Status.Should().Be(HeadIntegrityStatus.Intact);
        head.HeadSequence.Should().Be(5);
        adopted.VerifyIntegrity().IsValid.Should().BeTrue("the whole-log walk + the seeded head anchor both pass");
    }

    [Fact]
    [Trait("Category", "Release")] // 20 s on the Mac, suite of 2026-11-09
    public void A_crash_between_the_head_anchor_table_create_and_its_seed_rolls_back_atomically_then_adopts_clean()
    {
        // Migration #8 creates chain_head AND seeds its anchor in ONE transaction. Were the seed a separate commit,
        // a power loss between the two would leave a non-empty log carrying the table with NO anchor row, and on
        // reopen the ADR-0025 anti-laundering refusal would (correctly) decline to re-bless it, so an INTACT log
        // would verify as NoAnchor/TAMPERED.
        //
        // This test drives a crash in exactly that window (the HeadAnchorSeedCrashForTests seam throws after the table
        // is created, before the row is written): because create+seed share one transaction, the throw rolls BOTH
        // back. The DB must return to the pre-anchor schema (no chain_head, user_version 7) — never the
        // table-without-row crash state — and a clean reopen must then adopt and come up HEALTHY.
        using var path = new TempDbPath();
        SeedFiveEventsAndRewindToPreAnchor(path.DbFile);
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });

        // Open with the crash injected into migration #8's seed window: the seam throws AFTER chain_head is created
        // and BEFORE the anchor row is written, all inside migration #8's transaction.
        var crashingFactory = new SqliteConnectionFactory(new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            HeadAnchorSeedCrashForTests = () => throw new InvalidOperationException("simulated power loss between chain_head create and anchor seed"),
        });

        var thrown = Record.Exception(() =>
        {
            using var _crashing = new SqliteEventStore(crashingFactory, new ManualClock(Origin), new MonotonicIdGenerator());
        });

        // The constructor must surface the crash, and the schema must be UNCHANGED from the pre-anchor state:
        // the CREATE TABLE rolled back with the failed seed, so there is no half-adopted table-without-row.
        thrown.Should().BeOfType<InvalidOperationException>("the injected crash propagates out of construction");

        SqliteRaw.TableExists(factory, "chain_head").Should().BeFalse("migration #8 rolled back atomically — no table without its seed row");
        SqliteRaw.ReadUserVersion(factory).Should().Be(PreAnchorUserVersion, "the user_version cursor never advanced past the rolled-back migration");

        // The crash left a clean adopt-on-next-open state: a normal reopen now migrates + seeds the anchor and is HEALTHY.
        using var recovered = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        recovered.VerifyHead().IsIntact.Should().BeTrue("the next clean open adopts the head anchor");
        recovered.VerifyHead().Status.Should().Be(HeadIntegrityStatus.Intact);
        recovered.VerifyIntegrity().IsValid.Should().BeTrue("a clean adoption passes the full integrity walk");
    }

    // --- Determinism golden: tie the watermark to the frozen ChainHashTests constants ------------------

    [Fact]
    public void VerifyHead_watermark_matches_the_frozen_golden_head_anchor_constants_unkeyed()
    {
        // Construct EXACTLY ChainHashTests.ReferenceFrame at sequence 1: stream "s", kind "test.n.v1",
        // payload {"n":1}, schema 1, correlation "run-42", clock = 2026-06-01T12:00:00Z (the "O" text the
        // store writes equals ReferenceFrame.OccurredAtText), id "evt-1" (MonotonicIdGenerator's first id).
        // Therefore the unkeyed head chain hash and head anchor MUST equal the golden constants pinned in
        // ChainHashTests — a cross-OS-reproducible determinism witness for VerifyHead's watermark.
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        temp.Store.Append(new EventData
        {
            StreamId = "s",
            Kind = "test.n.v1",
            Payload = """{"n":1}""",
            SchemaVersion = 1,
            CorrelationId = "run-42",
        });

        var head = temp.Store.VerifyHead();
        head.HeadSequence.Should().Be(1);
        Convert.ToHexStringLower(head.HeadChainHash!)
            .Should().Be("ac2bf14f2edacc59406cf58247f9cd3e0387ad16a4d4f3365a6f8e818b5309f6",
                "the head's stored chain hash is the frozen unkeyed golden of ReferenceFrame from genesis");

        // And the committed anchor over (seq 1, that head hash) is the frozen unkeyed head-anchor golden.
        var anchor = ChainHash.ComputeHeadAnchor(null, head.HeadSequence, head.HeadChainHash!);
        Convert.ToHexStringLower(anchor)
            .Should().Be("47b298a8956b1beccb5a79dce0d8a74eec4d3633dad804c3b894ebd35d398137");
    }
}
