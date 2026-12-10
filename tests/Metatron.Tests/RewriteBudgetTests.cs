using Metatron.Sqlite;

namespace Metatron.Tests;

/// <summary>
/// The bounded rolling rewrite's lock-hold budget (Metatron ADR-0086): the work phase of a transaction leaves room for its
/// expected commit, and the commit-cost estimate reacts at once to a slower commit and only gradually to a faster one.
/// </summary>
public sealed class RewriteBudgetTests
{
    [Fact]
    public void The_hold_budget_leaves_room_for_the_expected_commit_and_the_estimate_is_pessimistic()
    {
        // A commit costs 50-100% of the work before it, so a budget that timed only the work phase would hold the lock for
        // several times the budget. Work plus the expected commit must fit the budget.
        var budget = TimeSpan.FromMilliseconds(200);
        SqliteEventStore.WorkBudget(budget, commitCostRatio: 1.0).Should().Be(TimeSpan.FromMilliseconds(100));
        SqliteEventStore.WorkBudget(budget, commitCostRatio: 3.0).Should().Be(TimeSpan.FromMilliseconds(50));
        SqliteEventStore.WorkBudget(Timeout.InfiniteTimeSpan, 1.0).Should().Be(Timeout.InfiniteTimeSpan);
        SqliteEventStore.WorkBudget(TimeSpan.Zero, 1.0).Should().Be(TimeSpan.Zero);

        var work = TimeSpan.FromMilliseconds(100);
        SqliteEventStore.NextCommitCostRatio(0.5, work, TimeSpan.FromMilliseconds(300))
            .Should().Be(3.0, "a slower commit raises the estimate at once");
        SqliteEventStore.NextCommitCostRatio(3.0, work, TimeSpan.FromMilliseconds(50))
            .Should().BeApproximately(2.5, 1e-9, "a faster commit lowers it by only a fifth of the gap");
        SqliteEventStore.NextCommitCostRatio(1.0, work, TimeSpan.FromSeconds(60))
            .Should().Be(4.0, "one pathological commit is clamped so it cannot starve the walk");
        SqliteEventStore.NextCommitCostRatio(1.0, work, TimeSpan.Zero)
            .Should().BeApproximately(0.82, 1e-9, "the floor of 0.1 keeps some room even after instant commits");
        SqliteEventStore.NextCommitCostRatio(1.7, TimeSpan.FromMilliseconds(0.5), TimeSpan.FromMilliseconds(40))
            .Should().Be(1.7, "a window too short to time leaves the estimate unchanged");
        SqliteEventStore.NextCommitCostRatio(1.7, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(40))
            .Should().Be(1.7, "exactly the 1 ms threshold is still too short to time");
        SqliteEventStore.NextCommitCostRatio(1.7, TimeSpan.FromMilliseconds(1) + TimeSpan.FromTicks(1), TimeSpan.FromMilliseconds(40))
            .Should().Be(4.0, "one tick past the threshold is timed, and this slow commit raises the estimate to the clamp");
    }
}
