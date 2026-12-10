using InkAndEcho.Composition;
using InkAndEcho.Engine;
using InkAndEcho.Events;
using InkAndEcho.Projection;
using InkAndEcho.Verification;
using Metatron.Security;
using Metatron.Sqlite;

namespace InkAndEcho.Tests;

/*
  The ending, and its fail-loud lesson. Reaching the final page, the player may WALK AWAY (the book and its
  vault persist) or perform the RITE OF REVOCATION (RevokeScopeKey over the campaign — every copy, vault
  included, goes dark). On a machine whose key store cannot revoke, the Rite is HONESTLY unavailable and the
  ending adapts to walk-away — never a silent downgrade. This proves both endings under both provider classes.
*/
public sealed class EndingsTests
{
    // A seed whose bot run reaches the final page uncaught and walks away, having shredded nothing, so chapter 1 is
    // intact for the revoke to darken. PINNED, not searched for at test time: a searched seed moves silently when the
    // bot or the page generator changes, and the guard below names the re-pin instead.
    internal const ulong EscapingNonShredSeed = 4;

    [Fact]
    public void The_pinned_escaping_seed_still_walks_away_without_shredding()
    {
        var (_, state, terminated) = ReplayParity.CanonicalRun(EscapingNonShredSeed, "Auto");

        terminated.Should().BeTrue("the pinned seed must finish");
        state.Outcome.Should().Be(RunOutcome.WalkedAway,
            "seed {0} must still reach the final page uncaught; if the bot or the pages changed, pin the first seed that"
            + " walks away without shredding", EscapingNonShredSeed);
        state.Scribe.ShreddedChapters.Should().BeEmpty("and it must shred nothing, or the revoke has no intact chapter to darken");
    }

    [Fact]
    [Trait("Category", "Release")] // 134 s on the Mac, suite of 2026-11-09
    public void The_rite_revokes_under_a_revocable_store_and_adapts_under_a_non_revocable_one()
    {
        // Revocable store (delegate-with-destroy): the Rite succeeds → revoked, and the pages go dark.
        using (var temp = new TempDir())
        {
            var db = temp.PathTo("book.db");
            using var store = StoreComposition.Open(db, TestKeys.Revocable(), DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
            var (engine, state) = DriveToFinalPage(store, EscapingNonShredSeed);

            engine.IsOver.Should().BeFalse("the run should reach the final page uncaught");
            state.FinalPageReached.Should().BeTrue();

            engine.PlayTurn(PlayerAction.Rite);

            state.Outcome.Should().Be(RunOutcome.Revoked);
            store.ReadStream("ch01").Should().OnlyContain(e => ShreddedPayload.IsShredded(e.Payload), "the Rite makes every copy go dark");
        }

        // Non-revocable store (unprotected file keys): the Rite is unavailable → adapted (walk-away), and
        // nothing is revoked. Fail-loud, never silently weaker.
        using (var temp = new TempDir())
        {
            var db = temp.PathTo("book.db");
            var keys = new UnprotectedFileKeyProvider(temp.PathTo("keys"));
            using var store = StoreComposition.Open(db, keys, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
            var (engine, state) = DriveToFinalPage(store, EscapingNonShredSeed);

            engine.PlayTurn(PlayerAction.Rite);

            state.Outcome.Should().Be(RunOutcome.WalkedAway, "the provider cannot revoke, so the ending adapts");
            store.ReadStream("ch01").Should().NotContain(e => ShreddedPayload.IsShredded(e.Payload), "nothing was revoked");
        }
    }

    // Drive the AutoScribe until the final page is reached (stopping BEFORE it would auto-walk-away), with the
    // real shred + revoke callbacks wired.
    internal static (TurnEngine Engine, CampaignState State) DriveToFinalPage(SqliteEventStore store, ulong seed)
    {
        var campaign = TestCampaign.StartOn(store, seed, withRevoke: true);
        campaign.PlayUntil(state => state.FinalPageReached);
        return (campaign.Engine, campaign.State);
    }
}
