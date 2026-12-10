using Metatron.Scripts;

namespace Metatron.Scripts.Tests;

/// <summary>
/// The arguments of the two game soak campaigns: <c>[count] [startSeed]</c> by position, or <c>-Count N -Seed S</c>
/// (and <c>--count</c>, <c>--seed</c>) by name. Every form means the same thing, and a bad count or seed is refused
/// before a Release build is started.
/// </summary>
public sealed class SoakCampaignTests
{
    [Fact]
    public void No_arguments_is_the_long_default_campaign()
    {
        SoakCampaign.Read([]).Should().Be((10_000L, 1UL));
    }

    [Theory]
    [InlineData("500 7")]
    [InlineData("-Count 500 -Seed 7")]
    [InlineData("--count 500 --seed 7")]
    [InlineData("--count=500 --seed=7")]
    [InlineData("-count 500 7")]
    public void Every_old_spelling_names_the_same_campaign(string typed)
    {
        SoakCampaign.Read(Split(typed)).Should().Be((500L, 7UL));
    }

    [Fact]
    public void A_seed_up_to_the_largest_64_bit_value_is_accepted()
    {
        SoakCampaign.Read(["3", "18446744073709551615"]).Seed.Should().Be(ulong.MaxValue);
    }

    [Theory]
    [InlineData("0", "at least 1")]
    [InlineData("-Count -5", "at least 1")]
    [InlineData("ten", "whole number")]
    [InlineData("3 -1", "-1")]
    [InlineData("3 --seed=-1", "non-negative")]
    [InlineData("3 18446744073709551616", "non-negative")]
    [InlineData("3 seven", "non-negative")]
    [InlineData("3 7 9", "unexpected argument '9'")]
    [InlineData("--rounds 3", "unknown option")]
    public void A_bad_count_seed_or_extra_argument_is_a_usage_error(string typed, string reason)
    {
        var read = () => SoakCampaign.Read(Split(typed));

        read.Should().Throw<UsageException>().WithMessage($"*{reason}*");
    }

    private static string[] Split(string typed) => typed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
