using MetatronGameKit.Rng;

namespace MetatronGameKit.Tests;

/*
  SplitMix64Rng is the determinism foundation for every game in the kit: goldens are only meaningful if the
  RNG is byte-identical everywhere, forever. These tests pin that:
    * KNOWN-ANSWER vectors against the published SplitMix64 reference output (so a future "optimization" that
      quietly changes the algorithm is caught immediately);
    * determinism (same seed ⇒ same stream);
    * DeriveChild independence + purity (child streams don't correlate and don't depend on parent draws).
*/
public sealed class SplitMix64RngTests
{
    [Fact]
    public void Matches_the_published_SplitMix64_reference_vectors_for_seed_zero()
    {
        // The canonical SplitMix64 output for seed 0 (Steele/Lea/Vigna reference; widely reproduced in test
        // suites). If our implementation ever drifts from the standard algorithm, this fails loudly.
        ulong[] expected =
        [
            0xE220A8397B1DCDAFUL,
            0x6E789E6AA1B965F4UL,
            0x06C45D188009454FUL,
            0xF88BB8A8724C81ECUL,
            0x1B39896A51A8749BUL,
        ];

        var rng = new SplitMix64Rng(0);
        var actual = new ulong[expected.Length];
        for (var i = 0; i < actual.Length; i++)
            actual[i] = rng.NextUInt64();

        actual.Should().Equal(expected);
    }

    [Fact]
    public void Same_seed_yields_an_identical_stream()
    {
        var a = new SplitMix64Rng(12345);
        var b = new SplitMix64Rng(12345);

        for (var i = 0; i < 1000; i++)
            a.NextUInt64().Should().Be(b.NextUInt64());
    }

    [Fact]
    public void NextUnit_stays_in_the_half_open_unit_interval()
    {
        var rng = new SplitMix64Rng(7);
        for (var i = 0; i < 10000; i++)
        {
            var u = rng.NextUnit();
            u.Should().BeGreaterThanOrEqualTo(0.0).And.BeLessThan(1.0);
        }
    }

    [Fact]
    public void NextInt_stays_in_range_and_rejects_a_non_positive_bound()
    {
        var rng = new SplitMix64Rng(99);
        var seen = new HashSet<int>();
        for (var i = 0; i < 10000; i++)
        {
            var value = rng.NextInt(6);
            value.Should().BeInRange(0, 5);
            seen.Add(value);
        }

        // In range is not enough: a function that always returned 0 would pass that. Over 10,000 draws every face shows.
        seen.Should().BeEquivalentTo([0, 1, 2, 3, 4, 5], "every value in the range is drawn");

        var badZero = () => rng.NextInt(0);
        badZero.Should().Throw<ArgumentOutOfRangeException>();
        var badNegative = () => rng.NextInt(-3);
        badNegative.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void DeriveChild_is_deterministic_for_the_same_salt()
    {
        var first = new SplitMix64Rng(42).DeriveChild(3);
        var second = new SplitMix64Rng(42).DeriveChild(3);

        for (var i = 0; i < 100; i++)
            first.NextUInt64().Should().Be(second.NextUInt64());
    }

    [Fact]
    public void DeriveChild_streams_differ_by_salt()
    {
        var childA = new SplitMix64Rng(42).DeriveChild(1);
        var childB = new SplitMix64Rng(42).DeriveChild(2);

        // Take the first draw from each; distinct salts must not collide on it. (A single-draw check is a
        // weak-but-sufficient smoke test that the two streams are genuinely different.)
        childA.NextUInt64().Should().NotBe(childB.NextUInt64());
    }

    [Fact]
    public void DeriveChild_ignores_how_many_draws_the_parent_has_taken()
    {
        // DeriveChild keys off the CONSTRUCTION seed, not the live state — so deriving after the parent has
        // drawn yields the same child as deriving from a fresh parent. This is what lets a subsystem grab its
        // sub-stream at any point without perturbing another subsystem's stream.
        var drawnParent = new SplitMix64Rng(42);
        for (var i = 0; i < 25; i++)
            drawnParent.NextUInt64();
        var childFromDrawn = drawnParent.DeriveChild(5);
        var childFromFresh = new SplitMix64Rng(42).DeriveChild(5);

        for (var i = 0; i < 100; i++)
            childFromDrawn.NextUInt64().Should().Be(childFromFresh.NextUInt64());
    }
}
