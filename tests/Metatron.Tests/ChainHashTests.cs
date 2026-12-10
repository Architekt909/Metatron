using CsCheck;
using Metatron.Security;

namespace Metatron.Tests;

/// <summary>
/// The canonical chain framing (Metatron ADR-0017). The known-answer constants below are GOLDEN: they
/// pin the exact byte layout, so ANY drift in the encoding — field order, length prefixes, presence
/// bytes, digest choice — fails here before it can silently invalidate every consumer's chain.
/// </summary>
public sealed class ChainHashTests
{
    private static readonly byte[] FixedKey = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];

    private static ChainFrame ReferenceFrame() => new()
    {
        Id = "evt-1",
        Sequence = 1,
        OccurredAtText = "2026-06-01T12:00:00.0000000+00:00",
        StreamId = "s",
        Kind = "test.n.v1",
        PayloadCodec = 0,
        StoredPayload = "{\"n\":1}"u8.ToArray(),
        SchemaVersion = 1,
        CorrelationId = "run-42",
        CausationId = null,
        Metadata = null,
    };

    [Fact]
    public void Known_answer_constants_pin_the_canonical_framing_forever()
    {
        // Minted once from the implementation at 0.14.0 and frozen: a mismatch here means the canonical
        // encoding CHANGED, which breaks every existing chain — that must never happen silently.
        Convert.ToHexStringLower(ChainHash.Compute(null, ChainHash.Genesis, ReferenceFrame()))
            .Should().Be("ac2bf14f2edacc59406cf58247f9cd3e0387ad16a4d4f3365a6f8e818b5309f6");
        Convert.ToHexStringLower(ChainHash.Compute(FixedKey, ChainHash.Genesis, ReferenceFrame()))
            .Should().Be("bac310e47b623b468e53e86d61e2cc68754c4bab12f68d838fd77364db1941d9");
    }

    [Fact]
    public void Known_answer_constants_pin_the_framing_of_every_optional_field()
    {
        // The reference frame leaves causation and metadata null, so each encodes as a lone presence byte, and swapping
        // their order or their slots would leave the constants above unchanged. This frame sets all three optional fields
        // to distinct values. Minted from an INDEPENDENT oracle (Python hashlib/hmac over the layout in the comment on
        // ChainHash.Encode), not from this implementation, so a shared framing mistake cannot pin itself.
        var frame = ReferenceFrame() with { CausationId = "cause-7", Metadata = "{\"m\":1}" };

        Convert.ToHexStringLower(ChainHash.Compute(null, ChainHash.Genesis, frame))
            .Should().Be("715c19674fddc2cd99f16ddad0489fb7a4d0c965ee6e1b9f2e958fd3c0febe3e");
        Convert.ToHexStringLower(ChainHash.Compute(FixedKey, ChainHash.Genesis, frame))
            .Should().Be("48dc8153fe2277477708e591038b4dbdf57a629ae4b504ec17fb2894b0fd1f76");
    }

    [Fact]
    public void Head_anchor_known_answer_constants_pin_the_canonical_framing_forever()
    {
        // The head anchor (ADR-0025) is committed on every append and is the tail-truncation detector, so
        // its frozen encoding gets the same golden treatment as the chain: minted once and pinned. A drift
        // would silently weaken tail detection (a re-anchored DB would no longer match an older verifier).
        // Minted once from the implementation at 0.22.0 and frozen — the head hash here is the golden
        // unkeyed chain hash of ReferenceFrame() from genesis (pinned by the test above), so this anchor is
        // fully reproducible by construction on every OS/arch (big-endian + UTF-8 + length-prefixed).
        var headHash = ChainHash.Compute(null, ChainHash.Genesis, ReferenceFrame());

        Convert.ToHexStringLower(ChainHash.ComputeHeadAnchor(null, 1, headHash))
            .Should().Be("47b298a8956b1beccb5a79dce0d8a74eec4d3633dad804c3b894ebd35d398137");
        Convert.ToHexStringLower(ChainHash.ComputeHeadAnchor(FixedKey, 1, headHash))
            .Should().Be("0a62a8e0198aba83659c2da8b999c1244e7e74022d041e2a941d28abee996dda");
    }

    [Fact]
    public void Rechain_marker_known_answer_constants_pin_the_canonical_framing_forever()
    {
        // The re-chain marker (ADR-0086) authenticates the one break a bounded re-chain leaves between transactions, so
        // its frozen encoding gets the same golden treatment. Minted at 0.43.0 from an INDEPENDENT oracle (Python
        // hashlib/hmac over the spec's layout: len-prefixed "metatron:rechain\0" · break (8 BE) · len-prefixed old ·
        // len-prefixed new), not from this implementation, so a shared framing mistake cannot pin itself.
        var newPredecessor = ChainHash.Compute(null, ChainHash.Genesis, ReferenceFrame());

        Convert.ToHexStringLower(ChainHash.ComputeRechainMarker(null, 2, ChainHash.Genesis, newPredecessor))
            .Should().Be("7df5fbb9035c1924a63074ccd3901bf71c34bb55dd66383bb792bc8d94d0414b");
        Convert.ToHexStringLower(ChainHash.ComputeRechainMarker(FixedKey, 2, ChainHash.Genesis, newPredecessor))
            .Should().Be("001a4eca587cfe25b63e450b129eb239deb9f157259fa6c22858c2faa306d539");
    }

    [Fact]
    public void Head_anchor_binds_the_sequence_and_the_head_hash_and_the_key()
    {
        var headHash = ChainHash.Compute(null, ChainHash.Genesis, ReferenceFrame());

        // The sequence is part of the anchor: dropping the newest rows (lower max sequence) changes it,
        // which is exactly how a truncated tail is caught even when the surviving chain recomputes cleanly.
        ChainHash.ComputeHeadAnchor(null, 5, headHash)
            .Should().NotEqual(ChainHash.ComputeHeadAnchor(null, 4, headHash), "head_sequence binds the anchor");

        var otherHash = ChainHash.Compute(null, headHash, ReferenceFrame());
        ChainHash.ComputeHeadAnchor(null, 5, headHash)
            .Should().NotEqual(ChainHash.ComputeHeadAnchor(null, 5, otherHash), "the head's chain hash binds the anchor");

        ChainHash.ComputeHeadAnchor(null, 5, headHash)
            .Should().NotEqual(ChainHash.ComputeHeadAnchor(FixedKey, 5, headHash), "keyed and unkeyed anchors must never match");
    }

    [Fact]
    public void Rechain_marker_binds_the_break_sequence_both_hashes_and_the_key()
    {
        var old = Enumerable.Repeat((byte)1, ChainHash.Length).ToArray();
        var neu = Enumerable.Repeat((byte)2, ChainHash.Length).ToArray();
        var baseline = ChainHash.ComputeRechainMarker(FixedKey, 10, old, neu);

        ChainHash.ComputeRechainMarker(FixedKey, 11, old, neu).Should().NotEqual(baseline, "the break sequence is bound");
        ChainHash.ComputeRechainMarker(FixedKey, 10, neu, neu).Should().NotEqual(baseline, "the old predecessor hash is bound");
        ChainHash.ComputeRechainMarker(FixedKey, 10, old, old).Should().NotEqual(baseline, "the new predecessor hash is bound");
        ChainHash.ComputeRechainMarker(null, 10, old, neu).Should().NotEqual(baseline, "keyed and unkeyed markers never coincide");
    }

    [Fact]
    public void Null_and_empty_optional_fields_frame_differently()
    {
        var withNull = ChainHash.Compute(null, ChainHash.Genesis, ReferenceFrame() with { CausationId = null });
        var withEmpty = ChainHash.Compute(null, ChainHash.Genesis, ReferenceFrame() with { CausationId = "" });

        withNull.Should().NotEqual(withEmpty, "the presence byte makes null and empty DISTINCT (ADR-0011 fields are nullable)");
    }

    [Fact]
    public void Length_prefixes_prevent_adjacent_field_ambiguity()
    {
        var ab_c = ChainHash.Compute(null, ChainHash.Genesis, ReferenceFrame() with { Id = "ab", StreamId = "c" });
        var a_bc = ChainHash.Compute(null, ChainHash.Genesis, ReferenceFrame() with { Id = "a", StreamId = "bc" });

        ab_c.Should().NotEqual(a_bc, "(\"ab\",\"c\") and (\"a\",\"bc\") must never collide");
    }

    [Fact]
    public void The_previous_hash_and_the_key_both_bind_the_result()
    {
        var fromGenesis = ChainHash.Compute(FixedKey, ChainHash.Genesis, ReferenceFrame());
        var fromOther = ChainHash.Compute(FixedKey, fromGenesis, ReferenceFrame());
        fromGenesis.Should().NotEqual(fromOther, "the chain link is part of every hash");

        var unkeyed = ChainHash.Compute(null, ChainHash.Genesis, ReferenceFrame());
        unkeyed.Should().NotEqual(fromGenesis, "keyed and unkeyed modes must never produce interchangeable chains");
    }

    [Trait("Category", "Property")]
    [Fact]
    public void Property_framing_is_deterministic_and_payload_sensitive()
    {
        // Invariant: identical frames always hash identically, and any single-byte payload change
        // changes the hash — the minimum bar for tamper evidence.
        var gen =
            from payload in Gen.Byte.Array[1, 64]
            from flip in Gen.Int[0, 63]
            select (payload, flip);

        gen.Sample(t =>
        {
            var (payload, flip) = t;
            var frame = ReferenceFrame() with { StoredPayload = payload };
            var first = ChainHash.Compute(FixedKey, ChainHash.Genesis, frame);
            var second = ChainHash.Compute(FixedKey, ChainHash.Genesis, frame);

            var index = flip % payload.Length;
            var mutated = (byte[])payload.Clone();
            mutated[index] ^= 0xFF;
            var tampered = ChainHash.Compute(FixedKey, ChainHash.Genesis, frame with { StoredPayload = mutated });

            return first.SequenceEqual(second) && !first.SequenceEqual(tampered);
        });
    }
}
