using CsCheck;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The tamper-evident chain over a real database (Metatron ADR-0017): every append chains (keyed and
/// unkeyed, across restarts); out-of-band edits to ANY chained field are caught at the exact sequence;
/// sanctioned maintenance (payload rewrite, truncation) re-anchors auditably so verification still
/// passes — while tampering AFTER maintenance is still caught; pre-chain rows verify as an anchored
/// prefix; and a failed expected-version append leaves the chain untouched.
/// </summary>
public sealed class SqliteIntegrityTests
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

    [Fact]
    public void An_untouched_log_verifies_clean_in_unkeyed_default_mode()
    {
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        for (var i = 1; i <= 5; i++)
            temp.Store.Append(Data("s", i));

        var report = temp.Store.VerifyIntegrity();

        report.IsValid.Should().BeTrue();
        report.CheckedCount.Should().Be(5);
        report.PreChainCount.Should().Be(0);
    }

    [Fact]
    public void A_keyed_chain_survives_restart_and_verifies_end_to_end()
    {
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Password = "chain", Pooling = false });
        var clock = new ManualClock(Origin);
        var ids = new MonotonicIdGenerator();
        // InMemoryKeyProvider derives deterministically from the name, so a NEW instance yields the SAME key —
        // modeling DPAPI/Keychain durability without OS state.
        using (var store = new SqliteEventStore(factory, clock, ids, chainKeyProvider: new InMemoryKeyProvider()))
        {
            store.Append(Data("s", 1));
            store.Append(Data("s", 2));
        }

        using (var store = new SqliteEventStore(factory, clock, ids, chainKeyProvider: new InMemoryKeyProvider()))
        {
            store.Append(Data("s", 3)); // must chain from the stored head, not restart at genesis

            var report = store.VerifyIntegrity();
            report.IsValid.Should().BeTrue();
            report.CheckedCount.Should().Be(3);
        }
    }

    [Fact]
    public void Out_of_band_edits_are_caught_at_the_exact_sequence()
    {
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        for (var i = 1; i <= 5; i++)
            store.Append(Data("s", i));

        // The attack the chain exists to expose: a different tool quietly rewrites a stored payload.
        SqliteRaw.Exec(factory, "UPDATE events SET payload = '{\"n\":999}' WHERE sequence = 3;");
        var report = store.VerifyIntegrity();
        report.IsValid.Should().BeFalse();
        report.FirstDivergenceSequence.Should().Be(3);

        // Ranged semantics: below the tamper is clean; from after it, the suffix is internally consistent.
        store.VerifyIntegrity(1, 2).IsValid.Should().BeTrue();
        store.VerifyIntegrity(fromSequence: 4).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("id", "'forged-id'")]
    [InlineData("occurred_at", "'2026-06-01T12:00:00.0000001+00:00'")]
    [InlineData("stream_id", "'forged-stream'")]
    [InlineData("kind", "'test.forged.v1'")]
    [InlineData("schema_version", "9")]
    [InlineData("correlation_id", "'forged-run'")]
    [InlineData("causation_id", "'forged-cause'")]
    [InlineData("metadata", "'{\"forged\":true}'")]
    public void An_out_of_band_edit_to_any_chained_column_is_caught_at_that_row(string column, string forgedValue)
    {
        // Every column the chain frames, each seeded with a non-null value so the edit changes real framed bytes (a
        // null optional field frames as a lone presence byte, which would hide a column dropped from the frame).
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        for (var i = 1; i <= 4; i++)
            store.Append(Data("s", i) with { CorrelationId = "run-" + i, CausationId = "cause-" + i, Metadata = $$"""{"m":{{i}}}""" });
        store.VerifyIntegrity().IsValid.Should().BeTrue("precondition: the untouched log verifies");

        SqliteRaw.Exec(factory, $"UPDATE events SET {column} = {forgedValue} WHERE sequence = 2;");

        var report = store.VerifyIntegrity();
        report.IsValid.Should().BeFalse($"{column} is chained");
        report.FirstDivergenceSequence.Should().Be(2);
    }

    [Fact]
    public void Sanctioned_rewrite_re_anchors_and_later_tampering_is_still_caught()
    {
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        for (var i = 1; i <= 5; i++)
            store.Append(Data("s", i));

        // The maintenance door's compaction (ADR-0007) legitimately changes stored bytes…
        store.Maintenance.RewritePayload(3, """{"n":3,"compacted":true}""");
        store.VerifyIntegrity().IsValid.Should().BeTrue("a sanctioned rewrite re-chains the suffix in the same transaction");

        // …and appends after the re-anchor still chain correctly.
        store.Append(Data("s", 6));
        store.VerifyIntegrity().IsValid.Should().BeTrue();

        // …while unsanctioned edits AFTER the re-anchor are still exposed.
        SqliteRaw.Exec(factory, "UPDATE events SET payload = '{\"n\":666}' WHERE sequence = 4;");
        var report = store.VerifyIntegrity();
        report.IsValid.Should().BeFalse();
        report.FirstDivergenceSequence.Should().Be(4);
    }

    [Fact]
    public void Truncation_re_chains_the_retained_log_from_genesis()
    {
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        for (var i = 1; i <= 6; i++)
            temp.Store.Append(Data("s", i));

        temp.Store.Maintenance.TruncateBelow(keepFromSequence: 4, coveredThroughSequence: 3);

        var report = temp.Store.VerifyIntegrity();
        report.IsValid.Should().BeTrue("the retained suffix was re-chained as one unit with the deletion");
        report.CheckedCount.Should().Be(3);

        // The chain head survived the re-anchor: new appends still verify.
        temp.Store.Append(Data("s", 7));
        temp.Store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    public void Pre_chain_rows_verify_as_an_anchored_prefix_and_a_late_hole_fails()
    {
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());

        SqliteRaw.InsertPreChainRows(factory, 2);

        store.Append(Data("s", 1));
        store.Append(Data("s", 2));

        var report = store.VerifyIntegrity();
        report.IsValid.Should().BeTrue();
        report.CheckedCount.Should().Be(4);
        report.PreChainCount.Should().Be(2, "rows predating the chain are anchored at adoption, not failed");

        // NULLing a chained row's hash cannot hide it: rows 1..3 now look like a longer pre-chain
        // prefix, but row 4's stored hash was computed against row 3's ORIGINAL hash — not genesis —
        // so the walk diverges at the first row after the forged prefix.
        SqliteRaw.Exec(factory, "UPDATE events SET chain_hash = NULL WHERE sequence = 3;");
        var holed = store.VerifyIntegrity();
        holed.IsValid.Should().BeFalse();
        holed.FirstDivergenceSequence.Should().Be(4);
    }

    [Fact]
    public void Adopting_a_chain_key_on_an_existing_log_requires_and_works_via_RechainLog()
    {
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
        var clock = new ManualClock(Origin);
        var ids = new MonotonicIdGenerator();

        // Yesterday: a log chained in the unkeyed default mode...
        using (var store = new SqliteEventStore(factory, clock, ids))
        {
            for (var i = 1; i <= 4; i++)
                store.Append(Data("s", i));
        }

        // ...today: the consumer supplies a chain key. The chain stores no per-row mode marker, so the
        // unkeyed prefix CANNOT verify under the key — the documented adoption trap RechainLog closes.
        using (var store = new SqliteEventStore(factory, clock, ids, chainKeyProvider: new InMemoryKeyProvider()))
        {
            store.VerifyIntegrity().IsValid.Should().BeFalse("unkeyed rows cannot recompute under HMAC");

            store.Maintenance.RechainLog();

            store.VerifyIntegrity().IsValid.Should().BeTrue("the whole log was re-anchored under the key");
            store.Append(Data("s", 5)); // and an append chains from the re-anchored head
            store.VerifyIntegrity().IsValid.Should().BeTrue();
            store.VerifyIntegrity().CheckedCount.Should().Be(5);
        }
    }

    [Fact]
    public void RechainLog_folds_a_pre_chain_prefix_into_the_chain()
    {
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());

        // Two rows written before the chain existed, then normal chained appends.
        SqliteRaw.InsertPreChainRows(factory, 2);
        store.Append(Data("s", 1));
        store.VerifyIntegrity().PreChainCount.Should().Be(2);

        store.Maintenance.RechainLog();

        var report = store.VerifyIntegrity();
        report.IsValid.Should().BeTrue();
        report.PreChainCount.Should().Be(0, "the anchored prefix is now chained like everything else");
        report.CheckedCount.Should().Be(3);
    }

    [Fact]
    public void A_failed_expected_version_append_leaves_the_chain_untouched()
    {
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        temp.Store.Append(Data("s", 1));

        var stale = () => temp.Store.Append(Data("s", 2), expectedStreamVersion: 0);
        stale.Should().Throw<ConcurrencyException>();

        temp.Store.Append(Data("s", 2), expectedStreamVersion: 1);
        temp.Store.VerifyIntegrity().IsValid.Should().BeTrue("a rolled-back append leaves the committed head for the next append to chain from");
    }

    [Trait("Category", "Property")]
    [Fact]
    [Trait("Category", "Release")] // 52 s on the Mac, suite of 2026-11-09
    public void Property_first_divergence_is_the_exact_tampered_sequence()
    {
        // The chain's core promise (ADR-0017): for ANY log size and ANY tampered position k, VerifyIntegrity
        // localizes the tampering to EXACTLY sequence k — no earlier (the prefix is clean), no later.
        var gen =
            from count in Gen.Int[1, 12]
            from k in Gen.Int[1, count]
            select (count, k);

        gen.Sample(t =>
        {
            var (count, k) = t;
            using var path = new TempDbPath();
            var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
            using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
            for (var i = 1; i <= count; i++)
                store.Append(Data("s", i));

            // Out-of-band edit to row k's payload: its recomputed hash must diverge at k and nowhere before.
            SqliteRaw.Exec(factory, $"UPDATE events SET payload = '{{\"n\":999}}' WHERE sequence = {k};");

            var report = store.VerifyIntegrity();
            return !report.IsValid && report.FirstDivergenceSequence == k;
        });
    }

    [Fact]
    public void Tail_truncation_is_caught_by_the_head_anchor_keyed()
    {
        // THE HEADLINE DETECTION (ADR-0025): deleting the newest rows leaves a shorter chain that still
        // recomputes cleanly — undetectable by the backward chain alone. The committed head anchor exposes
        // it: the actual max sequence no longer matches the recorded head, and a non-key-holder cannot forge
        // a matching anchor for the shorter tail.
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Password = "chain", Pooling = false });
        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: new InMemoryKeyProvider());
        for (var i = 1; i <= 6; i++)
            store.Append(Data("s", i));
        store.VerifyIntegrity().IsValid.Should().BeTrue();

        // A different tool quietly drops the two newest rows. The surviving 1..4 chain is internally
        // consistent (the deleted rows were the tail), so ONLY the head anchor can see the loss.
        SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence > 4;");

        var report = store.VerifyIntegrity();
        report.IsValid.Should().BeFalse("the recorded head (seq 6) no longer matches the truncated head (seq 4)");
        report.FirstDivergenceSequence.Should().Be(5, "the first dropped sequence is named");
        report.Failure.Should().Be(
            "Log head was truncated or altered: recorded head sequence 6, found 4: "
            + "the newest events were dropped or the head was rewritten outside a sanctioned append.");
    }

    [Fact]
    public void Tail_truncation_accidental_loss_is_caught_even_unkeyed()
    {
        // Even UNKEYED (corruption-evident only), the anchor detects a tail deleted outside the store.
        // Nothing re-anchored the head, so the
        // actual max falls below the recorded head and the whole-log check fails (ADR-0025).
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        for (var i = 1; i <= 5; i++)
            store.Append(Data("s", i));

        SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence > 3;");

        var report = store.VerifyIntegrity();
        report.IsValid.Should().BeFalse("accidental tail loss lowers the actual head below the recorded anchor");
        report.FirstDivergenceSequence.Should().Be(4, "the first dropped sequence is named");
    }

    [Fact]
    public void A_head_row_hash_rewritten_in_place_is_caught_at_the_head()
    {
        // A subtler tail attack: don't drop the head row, REWRITE it out of band. The per-row chain check already
        // reports it at the head; the anchor-only proof (a head the chain alone accepts) is in VerifyHeadTests.
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Password = "chain", Pooling = false });
        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: new InMemoryKeyProvider());
        for (var i = 1; i <= 4; i++)
            store.Append(Data("s", i));

        // Rewrite the head row's chain_hash to a value that is NOT what the writer committed; the anchor was
        // computed over the real head hash, so recomputing it from the altered head no longer matches.
        SqliteRaw.Exec(factory, "UPDATE events SET chain_hash = zeroblob(32) WHERE sequence = 4;");

        var report = store.VerifyIntegrity();
        report.IsValid.Should().BeFalse("the head row was altered, so neither the chain nor the head anchor recomputes");
        report.FirstDivergenceSequence.Should().Be(4);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("chain")]
    public void Sanctioned_maintenance_leaves_the_head_anchor_consistent(string? password)
    {
        // FALSE-POSITIVE GUARD (the part that, done wrong, breaks every legitimate maintenance op): a
        // normal append plus each head-moving maintenance verb must leave VerifyIntegrity GREEN, because
        // each re-anchors the head in the same transaction as its mutation (ADR-0025). Run keyed and unkeyed.
        IKeyProvider? key = password is null ? null : new InMemoryKeyProvider();
        using var path = new TempDbPath();
        // The unkeyed (password: null) theory case opens a file with no page-encryption password, so opt in to
        // the plaintext-at-rest guard (ADR-0035) exactly then.
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Password = password, Pooling = false, AllowUnencryptedAtRest = password is null });
        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: key);
        for (var i = 1; i <= 6; i++)
            store.Append(Data("s", i));
        store.VerifyIntegrity().IsValid.Should().BeTrue("a plain run anchors its head");

        // RewritePayload re-chains the rewritten row forward → the head hash changes → anchor re-committed.
        store.Maintenance.RewritePayload(6, """{"n":6,"compacted":true}""");
        store.VerifyIntegrity().IsValid.Should().BeTrue("RewritePayload of the head row re-anchors");

        store.Maintenance.RewritePayload(3, """{"n":3,"compacted":true}""");
        store.VerifyIntegrity().IsValid.Should().BeTrue("RewritePayload below the head re-anchors the suffix incl. the head");

        // RechainLog recomputes the whole chain → head hash changes → anchor re-committed.
        store.Maintenance.RechainLog();
        store.VerifyIntegrity().IsValid.Should().BeTrue("RechainLog re-anchors the head");

        // TruncateBelow removes a PREFIX → head sequence unchanged but its hash changes (now chains from
        // genesis) → anchor re-committed for the same sequence with the new hash.
        store.Maintenance.TruncateBelow(keepFromSequence: 3, coveredThroughSequence: 2);
        var afterTruncate = store.VerifyIntegrity();
        afterTruncate.IsValid.Should().BeTrue("TruncateBelow re-anchors the retained head");
        afterTruncate.CheckedCount.Should().Be(4);

        // And appends after every re-anchor still verify (each chains from the committed, re-anchored head).
        store.Append(Data("s", 7));
        store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    public void Full_truncation_anchors_the_empty_log_and_still_verifies()
    {
        // Edge case: truncate everything. The log is empty, the anchor records head sequence 0 / genesis,
        // and verification of the empty log passes — no false positive on a legitimately emptied log.
        using var temp = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
        for (var i = 1; i <= 3; i++)
            temp.Store.Append(Data("s", i));

        // keepFromSequence beyond the head removes the whole log; coveredThroughSequence proves it's safe.
        temp.Store.Maintenance.TruncateBelow(keepFromSequence: 4, coveredThroughSequence: 3);

        var report = temp.Store.VerifyIntegrity();
        report.IsValid.Should().BeTrue("an emptied log anchors at sequence 0 / genesis");
        report.CheckedCount.Should().Be(0);

        // A fresh append after a full truncation re-establishes a chain + anchor from genesis.
        temp.Store.Append(Data("s", 4));
        temp.Store.VerifyIntegrity().IsValid.Should().BeTrue();
    }

    [Fact]
    public void Deleting_the_head_anchor_to_launder_a_truncation_is_caught_on_reopen()
    {
        // ADR-0025: adopting an anchor whenever the row is missing would let a key-less attacker erase
        // tail-truncation protection — drop the newest rows AND delete the chain_head row, then reopen, and the store
        // would re-adopt the anchor at the *truncated* head (using the real key), hiding the loss. The store adopts
        // ONLY during a genuine migration-#8 upgrade; on an already-migrated log a missing anchor fails closed.
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
        using (var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator()))
        {
            for (var i = 1; i <= 6; i++)
                store.Append(Data("s", i));
            store.VerifyIntegrity().IsValid.Should().BeTrue();
        }

        // The attack: truncate the tail AND delete the anchor row (the schema stays at the anchor migration,
        // so this is NOT a legacy upgrade — it is tampering on an already-anchored log).
        SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence > 4; DELETE FROM chain_head;");

        using (var reopened = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator()))
        {
            var report = reopened.VerifyIntegrity();
            report.IsValid.Should().BeFalse(
                "an already-migrated log whose anchor row was deleted is no longer tail-protected — it must fail closed, not re-bless the truncated head");
            report.Failure.Should().Contain("anchor");
        }
    }
}
