using CsCheck;
using DragonSlime.Verification;

namespace DragonSlime.Tests;

/*
  The two load-bearing properties, as a CsCheck property test (the Full / pre-push gate):

    P1 — fold parity:      folding the logged events reproduces the live end-state.
    P2 — seed determinism: the same seed regenerates a BYTE-IDENTICAL event stream.

  Public seams only (ReplayParity drives the engine exactly as the game does). Seeds are drawn from the whole 64-bit
  space the game's seed lives in. A failure shrinks to the smallest offending seed automatically.
*/
public sealed class ReplayParityTests
{
    [Fact]
    [Trait("Category", "Property")]
    public void Every_seed_satisfies_fold_parity_and_seed_determinism() =>
        Gen.ULong.Sample(seed => ReplayParity.Check(seed, "Auto").Ok);

    [Theory]
    [InlineData(1UL)]
    [InlineData(7UL)]
    [InlineData(123456UL)]
    [InlineData(ulong.MaxValue)]
    [InlineData(ulong.MaxValue / 2)]
    public void Named_edge_seeds_are_deterministic(ulong seed)
    {
        var result = ReplayParity.Check(seed, "Auto");
        result.FoldParity.Should().BeTrue("folding the log must reproduce the live state");
        result.SeedDeterminism.Should().BeTrue("the same seed must regenerate the same event stream");
    }
}
