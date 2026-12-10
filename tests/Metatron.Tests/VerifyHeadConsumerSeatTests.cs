using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Consumer-seat acceptance for the O(1) head check (Metatron ADR-0025), encoding the per-redraw integrity loop
/// a UI consumer that re-verifies on every redraw drives — but on a SYNTHETIC domain (<c>ui.redraw.v1</c>),
/// never a real consumer type. The loop: hold a last-known-good (sequence, hash) watermark; each "redraw" call
/// <see cref="SqliteEventStore.VerifyHead"/>, and when the head moved past the watermark ALSO run an incremental
/// <c>VerifyIntegrity(watermark + 1)</c>; on a clean tick advance the watermark to the new head. The assertions:
/// the badge flips to broken WITHIN ONE redraw for a tail truncation, a head regression, and a frontier content
/// edit at/above the watermark; and once broken it stays broken (sticky) until a genuinely clean re-verify.
/// </summary>
public sealed class VerifyHeadConsumerSeatTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Redraw(int i) => new()
    {
        StreamId = "view",
        Kind = "ui.redraw.v1", // synthetic — Metatron never interprets it
        Payload = $$"""{"frame":{{i}}}""",
        SchemaVersion = 1,
    };

    private static (TempDbPath Path, SqliteConnectionFactory Factory, SqliteEventStore Store) NewStore()
    {
        var path = new TempDbPath();
        // Unencrypted file: the redraw loop concerns the keyed CHAIN, not the page cipher, and keying every connection open
        // would dominate the cost of the samples. VerifyHeadTests keeps a page-encrypted keyed case.
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
        var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: new InMemoryKeyProvider());
        return (path, factory, store);
    }

    [Fact]
    public void A_redraw_flips_to_broken_within_one_tick_on_a_tail_truncation()
    {
        var (path, factory, store) = NewStore();
        using var _ = path;
        using (store)
        {
            for (var i = 1; i <= 10; i++)
                store.Append(Redraw(i));
            var monitor = new RedrawMonitor(store);

            monitor.Redraw().Should().BeTrue("a clean log paints intact");
            monitor.Watermark.Should().Be(10, "a clean redraw advances the watermark to the head");

            SqliteRaw.Exec(factory, "DELETE FROM events WHERE sequence > 7;"); // a different tool drops the tail

            monitor.Redraw().Should().BeFalse("the truncation is caught within one redraw");
            monitor.LastStatus.Should().Be(HeadIntegrityStatus.TailTruncated);
        }
    }

    [Fact]
    public void A_redraw_flips_to_broken_within_one_tick_on_a_head_regression()
    {
        var (path, factory, store) = NewStore();
        using var _ = path;
        using (store)
        {
            for (var i = 1; i <= 8; i++)
                store.Append(Redraw(i));
            var monitor = new RedrawMonitor(store);
            monitor.Redraw().Should().BeTrue();

            // Roll the committed anchor back to seq 4 while the events table still holds 8 rows (head regression).
            var seq4 = store.ChainHashAt(4)!;
            var key = new InMemoryKeyProvider().GetOrCreateKey(SqliteEventStore.ChainKeyName, ChainHash.Length);
            SqliteRaw.WriteHeadAnchor(factory, 4, ChainHash.ComputeHeadAnchor(key, 4, seq4));

            monitor.Redraw().Should().BeFalse("the anchor regression is caught within one redraw");
            monitor.LastStatus.Should().Be(HeadIntegrityStatus.AnchorMismatch);
        }
    }

    [Fact]
    public void A_redraw_flips_to_broken_within_one_tick_on_a_frontier_content_edit_at_or_above_the_watermark()
    {
        // The head anchor alone is blind to an interior content edit — but the redraw loop ALSO runs the
        // incremental VerifyIntegrity(watermark+1) when the head has moved, which catches an edit at/above the
        // frontier. Model: paint clean at head 6 (watermark = 6), append two more (head now 8 > watermark), then
        // a different tool rewrites row 7 (>= watermark+1). The next redraw runs the incremental walk and breaks.
        var (path, factory, store) = NewStore();
        using var _ = path;
        using (store)
        {
            for (var i = 1; i <= 6; i++)
                store.Append(Redraw(i));
            var monitor = new RedrawMonitor(store);
            monitor.Redraw().Should().BeTrue();
            monitor.Watermark.Should().Be(6);

            store.Append(Redraw(7));
            store.Append(Redraw(8)); // head moved to 8; the next redraw will incremental-verify from watermark+1 = 7

            SqliteRaw.Exec(factory, "UPDATE events SET payload = '{\"frame\":999}' WHERE sequence = 7;");

            monitor.Redraw().Should().BeFalse("a frontier content edit at/above the watermark is caught by the incremental walk in one redraw");
            monitor.LastFrontierDivergence.Should().Be(7, "the incremental walk localizes it to the edited frontier row");
        }
    }

    [Fact]
    public void Broken_is_sticky_until_a_clean_re_verify()
    {
        var (path, factory, store) = NewStore();
        using var _ = path;
        using (store)
        {
            for (var i = 1; i <= 6; i++)
                store.Append(Redraw(i));
            var monitor = new RedrawMonitor(store);
            monitor.Redraw().Should().BeTrue();

            SqliteRaw.Exec(factory, "DELETE FROM chain_head;"); // anchor erased -> NoAnchor, never green

            monitor.Redraw().Should().BeFalse();
            monitor.LastStatus.Should().Be(HeadIntegrityStatus.NoAnchor);

            // Sticky: repeated redraws keep reporting broken while the fault persists (no spurious self-heal).
            for (var tick = 0; tick < 5; tick++)
                monitor.Redraw().Should().BeFalse("the badge stays broken while the anchor is still missing");

            // A genuine repair through the sanctioned door re-commits the anchor; only THEN does it re-verify clean.
            store.Maintenance.RechainLog();
            monitor.Redraw().Should().BeTrue("a sanctioned re-chain restores the anchor and the redraw paints intact again");
        }
    }

    /// <summary>
    /// The synthetic consumer's per-redraw integrity badge. Encapsulates the watermark discipline the spec
    /// prescribes: VerifyHead every tick; an incremental forward walk from the watermark when the head advanced;
    /// advance the watermark only on a fully clean tick. Returns whether this tick is "intact" for the badge.
    /// </summary>
    private sealed class RedrawMonitor(SqliteEventStore store)
    {
        public long Watermark { get; private set; }
        public HeadIntegrityStatus LastStatus { get; private set; }
        public long? LastFrontierDivergence { get; private set; }

        public bool Redraw()
        {
            LastFrontierDivergence = null;
            var head = store.VerifyHead();
            LastStatus = head.Status;
            if (!head.IsIntact)
                return false;

            // The head moved past the watermark — verify the freshly-arrived frontier without a whole-log walk.
            if (head.HeadSequence > Watermark)
            {
                var frontier = store.VerifyIntegrity(fromSequence: Watermark + 1);
                if (!frontier.IsValid)
                {
                    LastFrontierDivergence = frontier.FirstDivergenceSequence;
                    return false;
                }
            }

            // A clean tick: bank the new last-known-good watermark.
            Watermark = head.HeadSequence;
            return true;
        }
    }
}
