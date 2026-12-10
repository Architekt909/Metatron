using CsCheck;
using Metatron.Maintenance;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using static Metatron.Tests.RollingRewrite;

namespace Metatron.Tests;

/// <summary>
/// Batched compaction with a bounded write-lock hold (Metatron ADR-0086): <see cref="ICompactionMaintenance.RewritePayloads"/>
/// walks the log upward in short transactions, leaving at most ONE authenticated re-chain break between them.
/// Invariants pinned here:
/// (1) EQUIVALENCE — the finished call leaves exactly the state the same rewrites leave one row at a time (payloads and
///     every stored chain hash), for any transaction slicing;
/// (2) EVERY COMMIT VERIFIES — full walk, ranged walks around the break, the head anchor and a reopened instance all
///     accept a log with a re-chain in progress (the marker's tamper cases and the inspector are in
///     <see cref="RechainMarkerVerificationTests"/>);
/// (3) BOUNDED WORK — the call re-chains the suffix once, not once per transaction, and the lock is free between
///     transactions (appends interleave and are carried along);
/// (4) RESUMABLE — a stopped call (failure, cancellation) leaves a verifying log, and resuming, an empty call, or any
///     single-transaction re-chain (RewritePayload / RechainLog / TruncateBelow) finishes it;
/// (5) a scope key minted inside a rolled-back rewrite never outlives its row, on both rewrite paths.
/// </summary>
public sealed class RollingRewriteTests
{
    [Fact]
    public void A_rewrite_preserves_identity_and_only_payload_bytes_change()
    {
        using var db = new RollingRewriteDb();
        Seed(db.Store, 10);
        var before = db.Store.ReadFrom(0);

        var result = db.Store.Maintenance.RewritePayloads(
            [new(2, """{"shaped":2}"""), new(4, """{"shaped":4}"""), new(7, """{"shaped":7}""")], Rows(3));

        result.RewrittenCount.Should().Be(3);
        result.LastRewrittenSequence.Should().Be(7);
        result.RechainedThroughSequence.Should().Be(10);
        result.IsChainComplete.Should().BeTrue();
        result.CommittedTransactions.Should().Be(3, "rows 2..10 is 9 rows at 3 rows per transaction");

        var after = db.Store.ReadFrom(0);
        for (var i = 0; i < 10; i++)
        {
            var sequence = i + 1;
            after[i].Payload.Should().Be(sequence is 2 or 4 or 7 ? $$"""{"shaped":{{sequence}}}""" : before[i].Payload);
            after[i].Id.Should().Be(before[i].Id);
            after[i].Sequence.Should().Be(before[i].Sequence);
            after[i].OccurredAt.Should().Be(before[i].OccurredAt);
            after[i].Kind.Should().Be(before[i].Kind, "a rewrite never changes the kind (the consumer's revision stays consistent)");
            after[i].SchemaVersion.Should().Be(before[i].SchemaVersion);
            after[i].StreamId.Should().Be(before[i].StreamId);
        }

        BreakSequence(db.Factory).Should().BeNull("reaching the head removes the break");
        ShouldVerify(db.Store, "the finished walk re-anchored the head");
    }

    [Fact]
    [Trait("Category", "Release")] // 40 s on the Mac, suite of 2026-11-09
    public void Any_transaction_slicing_is_indistinguishable_from_the_same_rewrites_done_one_row_at_a_time()
    {
        // L2 property. Two stores seeded identically (fixed clock, same id prefix, one shared chain key) make the chain
        // deterministic, so any difference in what the rolling walk wrote or re-hashed shows up as a hash mismatch.
        var generator =
            from count in Gen.Int[1, 45]
            from picks in Gen.Bool.Array[count]
            from maxRows in Gen.Int[1, 14]
            from zeroDuration in Gen.Bool
            select (count, picks, maxRows, zeroDuration);

        generator.Sample(sample =>
        {
            var (count, picks, maxRows, zeroDuration) = sample;
            var chainKey = new InMemoryKeyProvider();
            using var batched = new RollingRewriteDb(chainKey);
            using var sequential = new RollingRewriteDb(chainKey);
            Seed(batched.Store, count);
            Seed(sequential.Store, count);

            var rewrites = Enumerable.Range(1, count).Where(s => picks[s - 1]).Select(s => new PayloadRewrite(s, Shaped(s))).ToList();
            var options = new PayloadRewriteOptions
            {
                MaxRowsPerTransaction = maxRows,
                MaxTransactionDuration = zeroDuration ? TimeSpan.Zero : Timeout.InfiniteTimeSpan,
            };

            batched.Store.Maintenance.RewritePayloads(rewrites, options);
            foreach (var rewrite in rewrites)
                sequential.Store.Maintenance.RewritePayload(rewrite.Sequence, rewrite.NewPayload);

            batched.Store.ReadFrom(0).Select(e => e.Payload).Should().Equal(sequential.Store.ReadFrom(0).Select(e => e.Payload));
            for (long s = 1; s <= count; s++)
                batched.Store.ChainHashAt(s).Should().Equal(sequential.Store.ChainHashAt(s), $"chain hash at sequence {s}");
            BreakSequence(batched.Factory).Should().BeNull();
            ShouldVerify(batched.Store, "the finished call left a verifying log");
        }, iter: 60);
    }

    [Fact]
    [Trait("Category", "Release")] // 14 s on the Mac, suite of 2026-11-09
    public void Every_commit_verifies_the_lock_is_free_between_transactions_and_the_suffix_is_walked_once()
    {
        using var db = new RollingRewriteDb(chainKey: new InMemoryKeyProvider());
        Seed(db.Store, 30);
        var reports = new List<PayloadRewriteProgress>();

        // Rewrites at 5, 6 and 20 with 4 rows per transaction: the walk covers 5..(head) exactly once.
        var result = db.Store.Maintenance.RewritePayloads(
            [new(5, Shaped(5)), new(6, Shaped(6)), new(20, Shaped(20))], Rows(4),
            new SyncProgress(progress =>
            {
                reports.Add(progress);

                // Mid-walk the log carries a break exactly at the next row to walk, and everything still verifies —
                // full walk, ranged walks starting below / at / above the break, a fresh instance, and the head anchor.
                if (!progress.IsChainComplete)
                {
                    var breakAt = progress.RechainedThroughSequence + 1;
                    BreakSequence(db.Factory).Should().Be(breakAt);
                    ShouldVerify(db.Store, $"commit {progress.CommittedTransactions} left a verifying log");
                    db.Store.VerifyIntegrity(fromSequence: breakAt - 1).IsValid.Should().BeTrue("a ranged walk crossing the break");
                    db.Store.VerifyIntegrity(fromSequence: breakAt).IsValid.Should().BeTrue("a ranged walk starting at the break");
                    db.Store.VerifyIntegrity(fromSequence: breakAt + 1).IsValid.Should().BeTrue("a ranged walk starting above it");
                    using (var other = db.Open())
                        other.VerifyIntegrity().IsValid.Should().BeTrue("another instance sees the same committed state");
                }

                // The gate is a re-entrant Monitor, so a same-thread append would succeed even while held: append from
                // ANOTHER thread, which can only finish if the transaction really released the lock.
                var append = Task.Run(() => db.Store.Append(Data("between", (int)progress.CommittedTransactions)));
                append.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the write lock is free between transactions");
            }));

        result.IsChainComplete.Should().BeTrue();
        result.RewrittenCount.Should().Be(3);
        // Deterministic: after transaction k the walk has reached row 4 + 4k while the head, grown by one append per
        // earlier callback, stands at 29 + k. The walk first reaches the head at k = 9 (row 40 >= head 38 is capped at 38).
        reports.Should().HaveCount(9);

        // Each transaction walked at most 4 rows, strictly upward, never revisiting a row: ONE pass over the suffix.
        var walkedThrough = reports.Select(r => r.RechainedThroughSequence).ToList();
        walkedThrough.Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        walkedThrough.Zip(walkedThrough.Skip(1), (a, b) => b - a).Should().OnlyContain(step => step >= 1 && step <= 4);
        walkedThrough[0].Should().Be(8, "the first transaction walks rows 5..8");

        // Appends that landed between transactions extended the suffix and were carried along to the end.
        var events = db.Store.ReadFrom(0);
        events.Where(e => e.StreamId == "between").Should().HaveCount(reports.Count);
        walkedThrough[^1].Should().Be(events[^2].Sequence, "the walk ended at the head as it stood before the final callback's append");
        events.Single(e => e.Sequence == 20).Payload.Should().Be(Shaped(20));
        BreakSequence(db.Factory).Should().BeNull();
        ShouldVerify(db.Store, "the finished walk plus interleaved appends verify");
    }

    [Fact]
    [Trait("Category", "Release")] // 55 s on the Mac, suite of 2026-11-09
    public void A_zero_time_budget_commits_after_every_internal_page()
    {
        // Four and a half internal pages: four full pages, then a final half page that reaches the head.
        const int page = SqliteEventStore.RollingRechainPageRows;
        using var db = new RollingRewriteDb();
        Seed(db.Store, (4 * page) + (page / 2));

        var result = db.Store.Maintenance.RewritePayloads(
            [new(1, Shaped(1))], new PayloadRewriteOptions { MaxRowsPerTransaction = int.MaxValue, MaxTransactionDuration = TimeSpan.Zero });

        result.CommittedTransactions.Should().Be(5, "a zero budget ends each transaction at its first page boundary");
        result.IsChainComplete.Should().BeTrue();
        ShouldVerify(db.Store, "time-sliced transactions leave the same verifying log");
    }

    [Fact]
    [Trait("Category", "Release")] // 10 s on the Mac, suite of 2026-11-09
    public void Mixed_verbatim_and_compressed_payloads_under_payload_encryption_survive_a_reopen_mid_walk()
    {
        using var db = new RollingRewriteDb(payloadKey: new InMemoryKeyProvider(), codec: new ZstdPayloadCodec());
        Seed(db.Store, 12);
        var small = """{"tiny":true}""";
        var large = $$"""{"big":"{{new string('z', 4000)}}"}""";

        // Stop after one transaction so a re-chain is in progress, then reopen and verify from a fresh instance.
        StopAfter(db.Store, [new(2, small), new(3, large), new(9, small)], Rows(4), windows: 1);
        db.Reopen();
        BreakSequence(db.Factory).Should().Be(6);
        ShouldVerify(db.Store, "a reopened instance verifies a log with a re-chain in progress");

        // Resume with the rewrites above what committed; the empty remainder of the first batch is just row 9.
        db.Store.Maintenance.RewritePayloads([new(9, small)], Rows(4)).IsChainComplete.Should().BeTrue();

        var events = db.Store.ReadFrom(0);
        events[1].Payload.Should().Be(small);
        events[2].Payload.Should().Be(large);
        events[8].Payload.Should().Be(small);
        ShouldVerify(db.Store, "rewritten under each row's own stream key");
    }

    [Fact]
    public void A_stopped_walk_resumes_to_exactly_the_sequential_result()
    {
        var chainKey = new InMemoryKeyProvider();
        using var db = new RollingRewriteDb(chainKey);
        using var reference = new RollingRewriteDb(chainKey);
        Seed(db.Store, 25);
        Seed(reference.Store, 25);
        var all = new long[] { 3, 4, 11, 17, 24 }.Select(s => new PayloadRewrite(s, Shaped(s))).ToList();

        var stopped = StopAfter(db.Store, all, Rows(3), windows: 2);
        stopped.LastRewrittenSequence.Should().Be(4);
        stopped.IsChainComplete.Should().BeFalse();
        ShouldVerify(db.Store, "a stopped walk leaves a verifying log");

        db.Store.Maintenance.RewritePayloads(all.Where(r => r.Sequence > stopped.LastRewrittenSequence), Rows(3));
        foreach (var rewrite in all)
            reference.Store.Maintenance.RewritePayload(rewrite.Sequence, rewrite.NewPayload);

        for (long s = 1; s <= 25; s++)
            db.Store.ChainHashAt(s).Should().Equal(reference.Store.ChainHashAt(s), $"chain hash at sequence {s}");
        ShouldVerify(db.Store, "the resumed walk finished cleanly");
    }

    [Fact]
    [Trait("Category", "Release")] // 21 s on the Mac, suite of 2026-11-09
    public void A_new_walk_below_a_pending_break_first_finishes_it_so_the_log_never_has_two_breaks()
    {
        var chainKey = new InMemoryKeyProvider();
        using var db = new RollingRewriteDb(chainKey);
        using var reference = new RollingRewriteDb(chainKey);
        Seed(db.Store, 20);
        Seed(reference.Store, 20);

        StopAfter(db.Store, [new(10, Shaped(10))], Rows(3), windows: 1);
        BreakSequence(db.Factory).Should().Be(13);

        // A fresh call whose lowest rewrite (2) lies below the break at 13.
        var breaks = new List<long?>();
        db.Store.Maintenance.RewritePayloads([new(2, Shaped(2)), new(15, Shaped(15))], Rows(3),
            new SyncProgress(_ => breaks.Add(BreakSequence(db.Factory))));

        foreach (var (sequence, payload) in new[] { (10L, Shaped(10)), (2L, Shaped(2)), (15L, Shaped(15)) })
            reference.Store.Maintenance.RewritePayload(sequence, payload);
        for (long s = 1; s <= 20; s++)
            db.Store.ChainHashAt(s).Should().Equal(reference.Store.ChainHashAt(s), $"chain hash at sequence {s}");
        breaks.Should().Contain((long?)null, "the pending walk was finished before the lower one began");
        ShouldVerify(db.Store, "finish-then-walk leaves a verifying log");
    }

    [Theory]
    [InlineData("empty call")]
    [InlineData("RewritePayload")]
    [InlineData("RechainLog")]
    [InlineData("TruncateBelow")]
    public void Every_other_re_chain_finishes_a_pending_break_in_its_own_transaction(string finisher)
    {
        using var db = new RollingRewriteDb(chainKey: new InMemoryKeyProvider());
        Seed(db.Store, 20);
        StopAfter(db.Store, [new(4, Shaped(4))], Rows(3), windows: 2);
        BreakSequence(db.Factory).Should().Be(10);

        switch (finisher)
        {
            case "empty call":
                db.Store.Maintenance.RewritePayloads([]).IsChainComplete.Should().BeTrue();
                break;
            case "RewritePayload":
                db.Store.Maintenance.RewritePayload(15, Shaped(15)); // ABOVE the break: must still start at the break
                break;
            case "RechainLog":
                db.Store.Maintenance.RechainLog();
                break;
            case "TruncateBelow":
                db.Store.Maintenance.TruncateBelow(keepFromSequence: 3, coveredThroughSequence: 2);
                break;
        }

        BreakSequence(db.Factory).Should().BeNull($"{finisher} re-chains the whole affected suffix and removes the break");
        ShouldVerify(db.Store, $"{finisher} leaves a whole, verifying chain");
        db.Store.Append(Data("after", 1));
        ShouldVerify(db.Store, "appends after the finish chain correctly");
    }

    [Fact]
    public void A_single_row_rewrite_between_two_windows_of_the_same_call_folds_the_break_and_the_walk_continues()
    {
        var chainKey = new InMemoryKeyProvider();
        using var db = new RollingRewriteDb(chainKey);
        using var reference = new RollingRewriteDb(chainKey);
        Seed(db.Store, 20);
        Seed(reference.Store, 20);

        var folded = false;
        db.Store.Maintenance.RewritePayloads([new(3, Shaped(3)), new(16, Shaped(16))], Rows(4), new SyncProgress(progress =>
        {
            if (folded)
                return;
            folded = true;
            BreakSequence(db.Factory).Should().Be(7);
            db.Store.Maintenance.RewritePayload(12, Shaped(12)); // folds the break mid-call
            BreakSequence(db.Factory).Should().BeNull();
        })).IsChainComplete.Should().BeTrue();

        foreach (var (sequence, payload) in new[] { (3L, Shaped(3)), (12L, Shaped(12)), (16L, Shaped(16)) })
            reference.Store.Maintenance.RewritePayload(sequence, payload);
        for (long s = 1; s <= 20; s++)
            db.Store.ChainHashAt(s).Should().Equal(reference.Store.ChainHashAt(s), $"chain hash at sequence {s}");
        ShouldVerify(db.Store, "the walk resumed over a whole chain after the fold");
    }

    [Fact]
    public void A_rewrite_to_identical_bytes_leaves_no_break_and_changes_no_hash()
    {
        using var db = new RollingRewriteDb();
        Seed(db.Store, 12);
        var before = Enumerable.Range(1, 12).Select(s => db.Store.ChainHashAt(s)).ToList();
        var breaks = new List<long?>();

        db.Store.Maintenance.RewritePayloads([new(2, """{"n":2}""")], Rows(3), new SyncProgress(_ => breaks.Add(BreakSequence(db.Factory))));

        breaks.Should().OnlyContain(b => b == null, "a window whose last row kept its hash has no break to record");
        Enumerable.Range(1, 12).Select(s => db.Store.ChainHashAt(s)).Should().BeEquivalentTo(before, o => o.WithStrictOrdering());
        ShouldVerify(db.Store, "an identical rewrite is a no-op for the chain");
    }

    [Fact]
    public void A_break_landing_on_an_autoincrement_gap_verifies_from_every_starting_point()
    {
        // A rolled-back append consumes an AUTOINCREMENT value, so sequences can skip. Model the gap directly, then stop a
        // walk so its break (7) names a sequence that does not exist; the next row is 10.
        using var db = new RollingRewriteDb(chainKey: new InMemoryKeyProvider());
        Seed(db.Store, 6);
        SqliteRaw.Exec(db.Factory, "UPDATE sqlite_sequence SET seq = seq + 3 WHERE name = 'events';");
        for (var i = 10; i <= 16; i++)
            db.Store.Append(Data("s", i));
        db.Store.ReadFrom(0).Select(e => e.Sequence).Should().Equal(1, 2, 3, 4, 5, 6, 10, 11, 12, 13, 14, 15, 16);

        StopAfter(db.Store, [new(4, Shaped(4))], Rows(3), windows: 1);
        BreakSequence(db.Factory).Should().Be(7);

        ShouldVerify(db.Store, "the break crosses the gap");
        foreach (var from in new long[] { 1, 5, 7, 8, 10, 11 })
            db.Store.VerifyIntegrity(fromSequence: from).IsValid.Should().BeTrue($"a ranged walk from {from}");
        db.Store.VerifyIntegrity(toSequence: 5).IsValid.Should().BeTrue("a ranged walk ending below the break is not an orphan");

        db.Store.Maintenance.RewritePayloads([]).IsChainComplete.Should().BeTrue();
        ShouldVerify(db.Store, "the walk finished across the gap");
    }

    [Fact]
    [Trait("Category", "Release")] // 25 s on the Mac, suite of 2026-11-09
    public void The_callers_enumerable_runs_outside_the_write_lock_even_when_a_window_outgrows_the_prefetch()
    {
        // One and a quarter prefetches of contiguous rewrites in ONE row budget: the off-lock prefetch runs dry once, so
        // the window must stop there and the next fetch must happen off-lock. The enumerable proves where it runs: every
        // 500th entry it appends from ANOTHER thread, which could only finish if the write lock was free.
        using var db = new RollingRewriteDb();
        const int count = SqliteMaintenance.MaxPrefetchedRewrites + (SqliteMaintenance.MaxPrefetchedRewrites / 4);
        foreach (var chunk in Enumerable.Range(1, count).Chunk(500))
            db.Store.Append(chunk.Select(i => Data("bulk", i)).ToList());

        IEnumerable<PayloadRewrite> Lazy()
        {
            for (long s = 1; s <= count; s++)
            {
                if (s % 500 == 0)
                    Task.Run(() => db.Store.Append(Data("probe", (int)s))).Wait(TimeSpan.FromSeconds(10))
                        .Should().BeTrue($"the enumerable ran under the write lock at entry {s}");
                yield return new PayloadRewrite(s, $$"""{"r":{{s}}}""");
            }
        }

        var result = db.Store.Maintenance.RewritePayloads(Lazy(), new PayloadRewriteOptions { MaxRowsPerTransaction = 100_000, MaxTransactionDuration = Timeout.InfiniteTimeSpan });

        result.RewrittenCount.Should().Be(count);
        result.CommittedTransactions.Should().Be(2, "the first window stopped when the prefetch ran dry");
        db.Store.ReadFrom(0).Where(e => e.StreamId == "bulk").Select(e => e.Payload)
            .Should().Equal(Enumerable.Range(1, count).Select(s => $$"""{"r":{{s}}}"""));
        ShouldVerify(db.Store, "a walk split by the prefetch is whole");
    }

    [Fact]
    [Trait("Category", "Release")] // 16 s on the Mac, suite of 2026-11-09
    public void A_throwing_enumerable_keeps_every_committed_transaction_and_surfaces_its_own_exception()
    {
        using var db = new RollingRewriteDb();
        Seed(db.Store, 20);

        static IEnumerable<PayloadRewrite> Broken()
        {
            for (long s = 1; s <= 10; s++)
                yield return new PayloadRewrite(s, $$"""{"b":{{s}}}""");
            throw new InvalidOperationException("the caller's source broke");
        }

        var act = () => db.Store.Maintenance.RewritePayloads(Broken(), Rows(4));

        act.Should().Throw<InvalidOperationException>().WithMessage("the caller's source broke");
        // Windows 1-2 (rows 1-8) committed; window 3 applied 9 and 10, reached the failure, and rolled back whole.
        db.Store.ReadFrom(0).Select(e => e.Payload).Take(10).Should().Equal(
            Enumerable.Range(1, 8).Select(s => $$"""{"b":{{s}}}""").Concat(["""{"n":9}""", """{"n":10}"""]));
        BreakSequence(db.Factory).Should().Be(9);
        ShouldVerify(db.Store, "a caller failure never leaves an unverifiable log");
    }

    [Fact]
    public void An_empty_call_with_nothing_in_progress_is_a_no_op()
    {
        using var db = new RollingRewriteDb();
        Seed(db.Store, 3);
        var head = db.Store.ChainHashAt(3);

        db.Store.Maintenance.RewritePayloads([]).Should().Be(new PayloadRewriteProgress(0, 0, 0, 0, IsChainComplete: true));

        db.Store.ChainHashAt(3).Should().Equal(head);
    }

    [Fact]
    public void A_missing_sequence_fails_the_transaction_that_reaches_it_and_keeps_the_earlier_ones()
    {
        using var db = new RollingRewriteDb();
        Seed(db.Store, 10);

        var act = () => db.Store.Maintenance.RewritePayloads(
            [new(1, """{"a":1}"""), new(2, """{"a":2}"""), new(999, """{"a":999}""")], Rows(4));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*no event at sequence 999*")
            .Which.Message.Should().Contain("last rewritten sequence 2");

        var payloads = db.Store.ReadFrom(0).Select(e => e.Payload).ToList();
        payloads[0].Should().Be("""{"a":1}""");
        payloads[1].Should().Be("""{"a":2}""");
        ShouldVerify(db.Store, "the rolled-back transaction left the committed log (and its break) intact");
    }

    [Fact]
    public void A_rewrite_past_the_head_is_refused_when_the_prefetch_drains_exactly_on_the_head_row()
    {
        // One row per transaction means a prefetch of one rewrite. Entry 5 is applied on the head row and empties the
        // buffer while entry 9 is still unread in the caller's sequence, so an empty buffer must not be read as exhausted
        // input: entry 9 has to be fetched, validated and refused, because a sequence that names no event is refused.
        using var db = new RollingRewriteDb();
        Seed(db.Store, 5);

        var act = () => db.Store.Maintenance.RewritePayloads([new(5, Shaped(5)), new(9, Shaped(9))], Rows(1));

        act.Should().Throw<InvalidOperationException>().WithMessage("*no event at sequence 9*");
        db.Store.ReadFrom(0).Single(e => e.Sequence == 5).Payload.Should().Be(Shaped(5), "the valid rewrite before it committed");
        ShouldVerify(db.Store, "the refused call left a verifying log");
    }

    [Fact]
    public void A_rewrite_past_the_head_is_refused_at_the_default_prefetch_boundary()
    {
        // The same hazard under DEFAULT options: a plan that rewrites every row of a log exactly one prefetch long drains
        // the off-lock buffer exactly on the head row. A stale extra entry, from a plan made against a longer log, must
        // still be refused rather than silently dropped.
        using var db = new RollingRewriteDb();
        const int count = SqliteMaintenance.MaxPrefetchedRewrites;
        foreach (var chunk in Enumerable.Range(1, count).Chunk(512))
            db.Store.Append(chunk.Select(i => Data("bulk", i)).ToList());

        var plan = Enumerable.Range(1, count + 1).Select(s => new PayloadRewrite(s, $$"""{"r":{{s}}}"""));
        var act = () => db.Store.Maintenance.RewritePayloads(plan);

        act.Should().Throw<InvalidOperationException>().WithMessage($"*no event at sequence {count + 1}*");
        ShouldVerify(db.Store, "the refused call left a verifying log");
    }

    [Fact]
    public void Invalid_arguments_are_refused_with_typed_errors_and_write_nothing()
    {
        using var db = new RollingRewriteDb();
        Seed(db.Store, 4);
        var head = db.Store.ChainHashAt(4);
        var maintenance = db.Store.Maintenance;

        ((Action)(() => maintenance.RewritePayloads(null!))).Should().Throw<ArgumentNullException>().WithParameterName("rewrites");
        ((Action)(() => maintenance.RewritePayloads([new(1, "{}")], new PayloadRewriteOptions { MaxRowsPerTransaction = 0 })))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName("options");
        ((Action)(() => maintenance.RewritePayloads([new(1, "{}")], new PayloadRewriteOptions { MaxTransactionDuration = TimeSpan.FromMilliseconds(-5) })))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName("options");
        ((Action)(() => maintenance.RewritePayloads([new(2, "{}"), new(1, "{}")])))
            .Should().Throw<ArgumentException>().WithParameterName("rewrites").WithMessage("*strictly ascending*1 follows 2*");
        ((Action)(() => maintenance.RewritePayloads([new(2, "{}"), new(2, "{}")])))
            .Should().Throw<ArgumentException>().WithParameterName("rewrites").WithMessage("*strictly ascending*");
        ((Action)(() => maintenance.RewritePayloads([new(1, "{}"), null!])))
            .Should().Throw<ArgumentException>().WithParameterName("rewrites").WithMessage("*null entry follows sequence 1*");
        ((Action)(() => maintenance.RewritePayloads([null!])))
            .Should().Throw<ArgumentException>().WithParameterName("rewrites").WithMessage("*first entry is null*");
        ((Action)(() => maintenance.RewritePayloads([new(1, null!)])))
            .Should().Throw<ArgumentException>().WithParameterName("rewrites").WithMessage("*sequence 1 has a null payload*");

        // Timeout.InfiniteTimeSpan is the documented "no time limit" sentinel, not an invalid negative.
        maintenance.RewritePayloads([], new PayloadRewriteOptions { MaxTransactionDuration = Timeout.InfiniteTimeSpan });

        db.Store.ReadFrom(0).Select(e => e.Payload).Should().Equal(Enumerable.Range(1, 4).Select(n => $$"""{"n":{{n}}}"""));
        db.Store.ChainHashAt(4).Should().Equal(head, "no refused call wrote or re-chained anything");
        BreakSequence(db.Factory).Should().BeNull();
    }

    [Fact]
    public void Cancellation_stops_between_transactions_and_a_later_call_finishes_the_walk()
    {
        using var db = new RollingRewriteDb();
        Seed(db.Store, 12);
        using var cancellation = new CancellationTokenSource();

        var act = () => db.Store.Maintenance.RewritePayloads(
            Enumerable.Range(1, 12).Select(s => new PayloadRewrite(s, $$"""{"c":{{s}}}""")),
            Rows(3),
            new SyncProgress(_ => cancellation.Cancel()),
            cancellation.Token);

        act.Should().Throw<OperationCanceledException>();
        db.Store.ReadFrom(0).Select(e => e.Payload).Take(4).Should().Equal("""{"c":1}""", """{"c":2}""", """{"c":3}""", """{"n":4}""");
        BreakSequence(db.Factory).Should().Be(4);
        ShouldVerify(db.Store, "cancellation never interrupts a transaction");

        db.Store.Maintenance.RewritePayloads(Enumerable.Range(4, 9).Select(s => new PayloadRewrite(s, $$"""{"c":{{s}}}""")), Rows(3));
        db.Store.ReadFrom(0).Select(e => e.Payload).Should().Equal(Enumerable.Range(1, 12).Select(s => $$"""{"c":{{s}}}"""));
        ShouldVerify(db.Store, "the resumed call finished the walk");
    }

    [Fact]
    public void A_second_bounded_walk_that_moves_the_break_stops_the_first_and_the_log_stays_consistent()
    {
        using var db = new RollingRewriteDb(chainKey: new InMemoryKeyProvider());
        Seed(db.Store, 30);
        using var rival = db.Open(); // a second instance on the same file, serialized only by SQLite's lock

        var act = () => db.Store.Maintenance.RewritePayloads([new(2, Shaped(2))], Rows(4), new SyncProgress(progress =>
        {
            if (progress.CommittedTransactions != 1)
                return;
            // Between the first walk's transactions, the rival adopts the break at 6 and walks ONE transaction past it.
            using var stopRival = new CancellationTokenSource();
            var rivalAct = () => rival.Maintenance.RewritePayloads([], Rows(4), new SyncProgress(_ => stopRival.Cancel()), stopRival.Token);
            rivalAct.Should().Throw<OperationCanceledException>();
        }));

        act.Should().Throw<InvalidOperationException>().WithMessage("*another bounded re-chain*moved the in-progress break to sequence 10*expected 6*");
        BreakSequence(db.Factory).Should().Be(10);
        ShouldVerify(db.Store, "neither walk ever left two breaks");
        db.Store.Maintenance.RewritePayloads([]).IsChainComplete.Should().BeTrue();
        ShouldVerify(db.Store, "the survivor finished cleanly");
    }

    [Fact]
    public void A_log_with_pre_chain_rows_is_refused_until_it_is_adopted()
    {
        using var db = new RollingRewriteDb();
        SqliteRaw.InsertPreChainRows(db.Factory, 2);
        db.Reopen();
        db.Store.Append(Data("s", 1));

        var act = () => db.Store.Maintenance.RewritePayloads([new(1, Shaped(1))]);
        act.Should().Throw<InvalidOperationException>().WithMessage("*RechainLog*");
        BreakSequence(db.Factory).Should().BeNull();

        db.Store.Maintenance.RechainLog();
        db.Store.Maintenance.RewritePayloads([new(1, Shaped(1))], Rows(1)).IsChainComplete.Should().BeTrue();
        ShouldVerify(db.Store, "after adoption the bounded walk works");
    }

    [Fact]
    public void Rewriting_a_shredded_scope_stores_the_redaction_in_place()
    {
        // The hard-delete companion (ADR-0018), batched: a shredded scope's ciphertext is replaced by a plaintext
        // redaction marker, exactly as the single-row rewrite does.
        using var db = new RollingRewriteDb(payloadKey: new InMemoryKeyProvider(), codec: new ZstdPayloadCodec());
        Seed(db.Store, 6); // streams s1, s2, s0, s1, s2, s0
        db.Store.Maintenance.ShredStreamKey("s1");

        db.Store.Maintenance.RewritePayloads([new(1, """{"redacted":true}"""), new(4, """{"redacted":true}""")], Rows(2));

        var events = db.Store.ReadFrom(0);
        events[0].Payload.Should().Be("""{"redacted":true}""");
        events[3].Payload.Should().Be("""{"redacted":true}""");
        events[1].Payload.Should().Be("""{"n":2}""", "other scopes are untouched");
        ShouldVerify(db.Store, "redaction re-chains like any rewrite");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_rolled_back_rewrite_never_leaves_an_unpersisted_scope_key_behind(bool batched)
    {
        // Both rewrite paths share this hazard. A scope whose rows predate payload encryption has no key row, so a rewrite
        // MINTS its key inside the maintenance transaction and the cache holds it at once. If that transaction rolls back
        // and the cached key survives it, the next append to the scope encrypts under a key that was never saved, and after
        // a restart that event cannot be read. Entered through the public surface: the rewrite fails after its writes (via
        // a test seam), then a real append, a real reopen, a real read.
        using var path = new TempDbPath();
        var payloadKeys = new InMemoryKeyProvider();
        var opens = 0;
        SqliteEventStore Open(IKeyProvider? payloadKey) => new(
            new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true }),
            new ManualClock(Origin), new MonotonicIdGenerator($"open{++opens}-"), payloadKeyProvider: payloadKey); // distinct ids per instance

        using (var legacy = Open(payloadKey: null))
            legacy.Append(Data("legacy", 1)); // written before payload encryption: no key row for "legacy"

        using (var store = Open(payloadKeys))
        {
            Action rewrite;
            if (batched)
            {
                store.AfterRewriteWindowPageForTests = () => throw new IOException("simulated failure mid-rewrite");
                rewrite = () => store.Maintenance.RewritePayloads([new(1, """{"shaped":1}""")]);
            }
            else
            {
                store.AfterReChainReadForTests = () => throw new IOException("simulated failure mid-rewrite");
                rewrite = () => store.Maintenance.RewritePayload(1, """{"shaped":1}""");
            }

            rewrite.Should().Throw<IOException>();
            store.AfterRewriteWindowPageForTests = null;
            store.AfterReChainReadForTests = null;

            store.Append(Data("legacy", 2)); // first use of the scope after the rollback
        }

        using var reopened = Open(payloadKeys);
        reopened.ReadStream("legacy").Select(e => e.Payload).Should().Equal("""{"n":1}""", """{"n":2}""");
        reopened.VerifyIntegrity().IsValid.Should().BeTrue();
    }
}
