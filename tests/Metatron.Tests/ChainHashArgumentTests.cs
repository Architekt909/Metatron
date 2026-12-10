using Metatron.Security;

namespace Metatron.Tests;

/// <summary>
/// The chain primitives' argument contract (Metatron ADR-0017 / ADR-0086): every hash a computation chains from or
/// binds is refused when null or not one digest long, and the refusal names both the offending parameter and what the
/// value is. The re-chain marker binds two hashes of the same type, so a caller that passes one of them wrong must be
/// told WHICH one — a bare "must be 32 bytes", or a NullReferenceException from inside the length check, would not.
/// </summary>
public sealed class ChainHashArgumentTests
{
    private static readonly byte[] Digest = new byte[ChainHash.Length];
    private static readonly byte[] OneByteShort = new byte[ChainHash.Length - 1];

    private static ChainFrame Frame() => new()
    {
        Id = "evt-1",
        Sequence = 1,
        OccurredAtText = "2026-06-01T12:00:00.0000000+00:00",
        StreamId = "s",
        Kind = "test.n.v1",
        PayloadCodec = 0,
        StoredPayload = "{\"n\":1}"u8.ToArray(),
        SchemaVersion = 1,
    };

    [Fact]
    public void Compute_names_the_previous_hash_when_it_is_not_one_digest_long()
    {
        var act = () => ChainHash.Compute(null, OneByteShort, Frame());

        act.Should().Throw<ArgumentException>()
            .WithMessage("Previous chain hash must be 32 bytes.*")
            .Which.ParamName.Should().Be("previous");
    }

    [Fact]
    public void Compute_refuses_a_null_previous_hash_naming_it()
    {
        var act = () => ChainHash.Compute(null, null!, Frame());

        act.Should().Throw<ArgumentNullException>().WithParameterName("previous");
    }

    [Fact]
    public void Compute_refuses_a_null_frame_naming_it()
    {
        var act = () => ChainHash.Compute(null, Digest, null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("frame");
    }

    [Fact]
    public void ComputeHeadAnchor_names_the_head_chain_hash_when_it_is_not_one_digest_long()
    {
        var act = () => ChainHash.ComputeHeadAnchor(null, 1, OneByteShort);

        act.Should().Throw<ArgumentException>()
            .WithMessage("Head chain hash must be 32 bytes.*")
            .WithParameterName("headChainHash");
    }

    [Fact]
    public void ComputeHeadAnchor_refuses_a_null_head_chain_hash_naming_it()
    {
        var act = () => ChainHash.ComputeHeadAnchor(null, 1, null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("headChainHash");
    }

    [Fact]
    public void ComputeRechainMarker_refuses_a_null_old_predecessor_hash_as_an_argument_error()
    {
        var act = () => ChainHash.ComputeRechainMarker(null, 2, null!, Digest);

        act.Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("oldPredecessorHash");
    }

    [Fact]
    public void ComputeRechainMarker_refuses_a_null_new_predecessor_hash_as_an_argument_error()
    {
        var act = () => ChainHash.ComputeRechainMarker(null, 2, Digest, null!);

        act.Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("newPredecessorHash");
    }

    [Fact]
    public void ComputeRechainMarker_names_the_old_predecessor_hash_when_it_is_not_one_digest_long()
    {
        var act = () => ChainHash.ComputeRechainMarker(null, 2, OneByteShort, Digest);

        act.Should().Throw<ArgumentException>()
            .WithMessage("Old predecessor chain hash must be 32 bytes.*")
            .Which.ParamName.Should().Be("oldPredecessorHash");
    }

    [Fact]
    public void ComputeRechainMarker_refuses_a_new_predecessor_hash_that_is_not_one_digest_long_naming_it()
    {
        // Without its own length check the marker would happily MAC a 31-byte hash: a marker that can never match the
        // 32-byte hash stored on the row below the break, so the break it describes could never be stepped across.
        var act = () => ChainHash.ComputeRechainMarker(null, 2, Digest, OneByteShort);

        act.Should().Throw<ArgumentException>()
            .WithMessage("New predecessor chain hash must be 32 bytes.*")
            .Which.ParamName.Should().Be("newPredecessorHash");
    }
}
