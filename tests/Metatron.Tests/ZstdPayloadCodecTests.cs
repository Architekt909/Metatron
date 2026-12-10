using System.Text;
using Metatron.Sqlite;
using ZstdSharp;

namespace Metatron.Tests;

/// <summary>
/// <see cref="ZstdPayloadCodec"/>'s compression level: any <c>int</c> constructs a working codec, because zstd clamps
/// a level outside its supported range to the nearest bound. A consumer that configured a level above the maximum
/// gets maximum compression, never a construction failure.
/// </summary>
public sealed class ZstdPayloadCodecTests
{
    // Compressible JSON: the frames at the two ends of the level range differ from the frame at the default level.
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes(
        string.Concat(Enumerable.Range(0, 200).Select(i => $$"""{"stream":"orders-{{i % 7}}","amount":{{i * 37 % 1000}},"note":"repeat"},""")));

    public static TheoryData<int, int> OutOfRangeLevels => new()
    {
        { Compressor.MaxCompressionLevel + 1, Compressor.MaxCompressionLevel },
        { int.MaxValue, Compressor.MaxCompressionLevel },
        { Compressor.MinCompressionLevel - 1, Compressor.MinCompressionLevel },
        { int.MinValue, Compressor.MinCompressionLevel },
    };

    [Theory]
    [MemberData(nameof(OutOfRangeLevels))]
    public void An_out_of_range_level_round_trips_at_the_nearest_supported_level(int level, int clampedTo)
    {
        // Precondition: the bound's frame differs from the default level's, so the equality below rules out an
        // out-of-range level quietly falling back to the default. It cannot tell the bound from the level beside it:
        // at both ends of the range neighbouring levels frame this payload identically (measured), so the two are
        // indistinguishable in what the codec stores.
        new ZstdPayloadCodec().Encode(Payload)
            .Should().NotEqual(new ZstdPayloadCodec(clampedTo).Encode(Payload), "the default level and level {0} must frame this payload differently", clampedTo);

        var codec = new ZstdPayloadCodec(level);

        var encoded = codec.Encode(Payload);

        codec.Decode(encoded).Should().Equal(Payload, "a payload compressed at a clamped level must decode unchanged");
        encoded.Should().Equal(new ZstdPayloadCodec(clampedTo).Encode(Payload), "zstd clamps level {0} to {1}", level, clampedTo);
    }

    [Fact]
    public void Level_zero_compresses_at_the_default_level()
    {
        // zstd reads level 0 as "its default", which is 3 (ZSTD_CLEVEL_DEFAULT), the codec's own default too.
        const int ZstdDefaultLevel = 3;

        new ZstdPayloadCodec(0).Encode(Payload).Should().Equal(new ZstdPayloadCodec(ZstdDefaultLevel).Encode(Payload));
    }

    [Fact]
    public void The_boundary_levels_of_the_supported_range_round_trip()
    {
        foreach (var level in new[] { Compressor.MinCompressionLevel, Compressor.MaxCompressionLevel })
        {
            var codec = new ZstdPayloadCodec(level);
            codec.Decode(codec.Encode(Payload)).Should().Equal(Payload, "level {0} is inside the supported range", level);
        }
    }
}
