using CsCheck;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The documented honest boundary of incremental verification (Metatron ADR-0025 / the VerifyHead remark):
/// pairing the O(1) head check with an incremental <c>VerifyIntegrity(watermark + 1)</c> forward walk catches a
/// content rewrite of ANY row at or after the watermark WITHOUT a whole-log walk — but is deliberately blind to
/// a retroactive edit BELOW the watermark, which only the full <see cref="SqliteEventStore.VerifyIntegrity()"/>
/// backstop catches. Both halves are asserted: the incremental walk is the cheap frontier guard, the full walk
/// is the periodic deep backstop. An incremental walk anchors on the predecessor's stored hash, so the first
/// row it actually recomputes is <c>watermark + 1</c>.
/// </summary>
public sealed class IncrementalVerifyBoundaryTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(string stream, int i) => new()
    {
        StreamId = stream,
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{i}}}""",
        SchemaVersion = 1,
    };

    private static (TempDbPath Path, SqliteConnectionFactory Factory, SqliteEventStore Store) NewStore()
    {
        var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
        var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator());
        return (path, factory, store);
    }

    [Fact]
    public void A_behind_watermark_edit_is_missed_by_the_incremental_walk_but_caught_by_the_full_backstop()
    {
        // THE BOUNDARY (both halves). An edit BELOW the watermark is in the trusted prefix the incremental walk
        // skips, so VerifyIntegrity(w+1) passes — that is the honest, documented limitation, not a bug. The full
        // VerifyIntegrity() walks from genesis and catches it. A consumer relies on BOTH: cheap frontier + deep backstop.
        var (path, factory, store) = NewStore();
        using var _ = path;
        using (store)
        {
            for (var i = 1; i <= 10; i++)
                store.Append(Data("s", i));
            const long w = 6;

            // Retroactively rewrite a row BELOW the watermark (seq 2).
            SqliteRaw.Exec(factory, "UPDATE events SET payload = '{\"n\":111}' WHERE sequence = 2;");

            // HALF 1 — the incremental walk trusts the prefix below w, so it does NOT see the edit.
            store.VerifyIntegrity(fromSequence: w + 1).IsValid.Should()
                .BeTrue("an edit below the watermark is in the trusted prefix the incremental walk skips");

            // The head anchor is also blind to an interior content edit (the head row + sequence are unchanged).
            store.VerifyHead().IsIntact.Should().BeTrue("a below-watermark content edit does not move or rewrite the head");

            // HALF 2 — the full backstop walk from genesis catches it at the exact tampered sequence.
            var full = store.VerifyIntegrity();
            full.IsValid.Should().BeFalse("the full walk from genesis catches a below-watermark edit");
            full.FirstDivergenceSequence.Should().Be(2);
        }
    }

    [Fact]
    public void At_watermark_payload_edit_without_a_rehash_is_a_below_frontier_edit_caught_only_by_the_full_walk()
    {
        // Precise corner: editing the watermark row's PAYLOAD (seq == w) leaves its stored hash in place, and the
        // incremental walk anchors on that stored hash and starts at w+1 — so it passes. This is the same trusted-
        // prefix boundary as a below-watermark edit; documented as such. The full walk still catches it at w.
        var (path, factory, store) = NewStore();
        using var _ = path;
        using (store)
        {
            for (var i = 1; i <= 8; i++)
                store.Append(Data("s", i));
            const long w = 5;

            SqliteRaw.Exec(factory, $"UPDATE events SET payload = '{{\"n\":222}}' WHERE sequence = {w};");

            store.VerifyIntegrity(fromSequence: w + 1).IsValid.Should()
                .BeTrue("the walk anchors on the watermark row's UNCHANGED stored hash and starts above it");
            store.VerifyIntegrity().FirstDivergenceSequence.Should().Be(w, "the full walk recomputes the watermark row and diverges");
        }
    }

    [Trait("Category", "Property")]
    [Fact]
    [Trait("Category", "Release")] // 33 s on the Mac, suite of 2026-11-09
    public void Property_incremental_walk_catches_exactly_the_rewrites_at_or_above_the_watermark_frontier()
    {
        // Invariant (the boundary as a law): for a log of N rows, a watermark w in 1..N-1, and a tampered row k
        // in 1..N — VerifyIntegrity(w+1) reports invalid IFF k >= w+1 (k is inside the incremental walk), and then
        // names k itself; for k <= w it stays valid (trusted prefix) yet the FULL walk is always invalid, at k. Names
        // both directions; k = w+1 is the frontier row, the first one the incremental walk recomputes.
        var gen =
            from count in Gen.Int[3, 14]
            from w in Gen.Int[1, count - 1]
            from k in Gen.Int[1, count]
            select (count, w, k);

        gen.Sample(t =>
        {
            var (count, w, k) = t;
            var (path, factory, store) = NewStore();
            using var _ = path;
            using (store)
            {
                for (var i = 1; i <= count; i++)
                    store.Append(Data("s", i));

                SqliteRaw.Exec(factory, $"UPDATE events SET payload = '{{\"n\":424242}}' WHERE sequence = {k};");

                var incremental = store.VerifyIntegrity(fromSequence: w + 1);
                var full = store.VerifyIntegrity();

                var incrementalCorrect = k >= w + 1
                    ? !incremental.IsValid && incremental.FirstDivergenceSequence == k
                    : incremental.IsValid;
                // Any single-row content rewrite is always detected by the full walk from genesis, at that row.
                return incrementalCorrect && !full.IsValid && full.FirstDivergenceSequence == k;
            }
        });
    }
}
