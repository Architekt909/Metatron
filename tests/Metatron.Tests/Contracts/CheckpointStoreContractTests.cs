using Metatron.Projections;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests.Contracts;

/// <summary>A checkpoint store under test plus the disposable owning its resources.</summary>
internal interface ICheckpointStoreContext : IDisposable
{
    ICheckpointStore Store { get; }
}

/// <summary>
/// Cross-implementation contract for <see cref="ICheckpointStore"/> (Metatron ADR-0008): a per-projection
/// cursor that is 0 when unset, upserts, and is isolated by name. Authored once and run against both the
/// in-memory double and the SQLite store so they stay identical.
/// </summary>
public abstract class CheckpointStoreContractTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private protected abstract ICheckpointStoreContext NewStore();

    [Fact]
    public void An_unknown_projection_is_at_position_zero()
    {
        using var ctx = NewStore();
        ctx.Store.GetPosition("never-set").Should().Be(0);
    }

    [Fact]
    public void SetPosition_then_GetPosition_round_trips()
    {
        using var ctx = NewStore();
        ctx.Store.SetPosition("p", 7);
        ctx.Store.GetPosition("p").Should().Be(7);
    }

    [Fact]
    public void SetPosition_is_an_upsert_not_history()
    {
        using var ctx = NewStore();
        ctx.Store.SetPosition("p", 7);
        ctx.Store.SetPosition("p", 9); // the cursor is replaceable
        ctx.Store.GetPosition("p").Should().Be(9);
    }

    [Fact]
    public void Positions_are_isolated_by_projection_name()
    {
        using var ctx = NewStore();
        ctx.Store.SetPosition("a", 3);
        ctx.Store.SetPosition("b", 11);

        ctx.Store.GetPosition("a").Should().Be(3);
        ctx.Store.GetPosition("b").Should().Be(11);
    }

    [Fact]
    public void Rejects_an_empty_name_and_a_negative_position()
    {
        using var ctx = NewStore();
        ((Action)(() => ctx.Store.GetPosition(""))).Should().Throw<ArgumentException>();
        ((Action)(() => ctx.Store.SetPosition("", 1))).Should().Throw<ArgumentException>();
        ((Action)(() => ctx.Store.SetPosition("p", -1))).Should().Throw<ArgumentOutOfRangeException>();
    }

    /// <summary>Runs the contract against the in-memory double.</summary>
    public sealed class InMemory : CheckpointStoreContractTests
    {
        private sealed class Context : ICheckpointStoreContext
        {
            public ICheckpointStore Store { get; } = new InMemoryCheckpointStore();
            public void Dispose() { }
        }

        private protected override ICheckpointStoreContext NewStore() => new Context();
    }

    /// <summary>Runs the contract against the real SQLite checkpoint store.</summary>
    public sealed class Sqlite : CheckpointStoreContractTests
    {
        private sealed class Context : ICheckpointStoreContext
        {
            private readonly TempEventStore _fixture;

            public Context()
            {
                _fixture = new TempEventStore(new ManualClock(Origin), new MonotonicIdGenerator());
                Store = new SqliteCheckpointStore(_fixture.Store);
            }

            public ICheckpointStore Store { get; }

            public void Dispose() => _fixture.Dispose();
        }

        private protected override ICheckpointStoreContext NewStore() => new Context();
    }
}
