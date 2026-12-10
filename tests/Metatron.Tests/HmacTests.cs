using System.Text;
using Metatron.Security;

namespace Metatron.Tests;

/// <summary>HMAC helper (Metatron ADR-0001): deterministic, key-separated HMAC-SHA256.</summary>
public sealed class HmacTests
{
    // RFC 4231 section 4 test cases 1, 2, 3 and 6 for HMAC-SHA-256: a short key, a key shorter than the output, a
    // key and data of repeated bytes, and a key longer than the hash block (which HMAC hashes first). A known
    // answer is the only check that tells HMAC-SHA256 apart from any other deterministic keyed hash.
    public static TheoryData<string, string, string> Rfc4231Vectors => new()
    {
        { string.Concat(Enumerable.Repeat("0b", 20)), Convert.ToHexString("Hi There"u8), "b0344c61d8db38535ca8afceaf0bf12b881dc200c9833da726e9376c2e32cff7" },
        { Convert.ToHexString("Jefe"u8), Convert.ToHexString("what do ya want for nothing?"u8), "5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843" },
        { string.Concat(Enumerable.Repeat("aa", 20)), string.Concat(Enumerable.Repeat("dd", 50)), "773ea91e36800e46854db8ebd09181a72959098b3ef8c122d9635514ced565fe" },
        { string.Concat(Enumerable.Repeat("aa", 131)), Convert.ToHexString("Test Using Larger Than Block-Size Key - Hash Key First"u8), "60e431591ee0b67f0d8a26aacbf5b77f8e0bc6213728c5140546040f0ee37f54" },
    };

    [Theory]
    [MemberData(nameof(Rfc4231Vectors))]
    public void Compute_matches_the_RFC_4231_known_answers(string keyHex, string dataHex, string expectedMacHex)
    {
        var key = Convert.FromHexString(keyHex);
        var data = Convert.FromHexString(dataHex);

        Hmac.Compute(key, data).Should().Equal(Convert.FromHexString(expectedMacHex));
        Hmac.ComputeHex(key, data).Should().Be(expectedMacHex, "ComputeHex is the lowercase hex of the same MAC");
    }

    [Fact]
    public void Compute_is_deterministic_for_the_same_key_and_data()
    {
        byte[] key = [1, 2, 3, 4];
        var data = Encoding.UTF8.GetBytes("hello");

        var first = Hmac.Compute(key, data);
        var second = Hmac.Compute(key, data);

        first.Should().Equal(second).And.HaveCount(32);
    }

    [Fact]
    public void Compute_differs_for_different_keys()
    {
        var data = Encoding.UTF8.GetBytes("hello");
        Hmac.Compute([1], data).Should().NotEqual(Hmac.Compute([2], data));
    }

    [Fact]
    public void ComputeHex_is_the_lowercase_hex_of_Compute()
    {
        byte[] key = [9];
        var data = Encoding.UTF8.GetBytes("x");

        Hmac.ComputeHex(key, data).Should().Be(Convert.ToHexStringLower(Hmac.Compute(key, data)));
    }

    [Fact]
    public void Compute_rejects_null_arguments()
    {
        byte[] key = [9];
        byte[] data = [1, 2, 3];

        Action nullKey = () => Hmac.Compute(null!, data);
        nullKey.Should().Throw<ArgumentNullException>();

        // The guard names "data"; the framework's HashData would name "source", so asserting the param name
        // pins OUR guard rather than accidentally relying on the framework throwing for us.
        Action nullData = () => Hmac.Compute(key, null!);
        nullData.Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("data");
    }
}
