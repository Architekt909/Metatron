using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Adversarial fail-loud battery for the O(1) head check (Metatron ADR-0025): corrupt the committed anchor MAC
/// and the head row's chain hash at EVERY byte position (a whole-byte flip, and a lone-bit flip in each anchor byte) and at every truncation length, and
/// assert <see cref="SqliteEventStore.VerifyHead"/> ALWAYS reports a typed, intact==false result — it must
/// never, for any corruption, claim the head is intact, and it must never throw an unexpected exception (a
/// corrupt store is a verdict, not a crash). The exhaustive per-position sweep is the objective check that no
/// byte of either commitment is silently ignored.
/// </summary>
public sealed class VerifyHeadFuzzTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int i) => new()
    {
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{i}}}""",
        SchemaVersion = 1,
    };

    // A keyed CHAIN (the anchor is an HMAC under the chain key) on an unencrypted file: page encryption plays no part in
    // the anchor check, and keying every one of the sweep's connection opens would dominate its cost.
    private static (TempDbPath Path, SqliteConnectionFactory Factory, SqliteEventStore Store) NewStore()
    {
        var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
        var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: new InMemoryKeyProvider());
        return (path, factory, store);
    }

    [Fact]
    [Trait("Category", "Release")] // 13 s on the Mac, suite of 2026-11-09
    public void Flipping_any_single_byte_of_the_anchor_MAC_is_caught_at_every_position()
    {
        var (path, factory, store) = NewStore();
        using var _ = path;
        using (store)
        {
            for (var i = 1; i <= 5; i++)
                store.Append(Data(i));
            var pristine = SqliteRaw.ReadHeadAnchor(factory);
            store.VerifyHead().IsIntact.Should().BeTrue("the pristine anchor is intact");

            for (var pos = 0; pos < pristine.Anchor.Length; pos++)
            {
                SqliteRaw.WriteHeadAnchorBlob(factory, Corrupt.FlipByteAt(pristine.Anchor, pos));

                var head = store.VerifyHead();
                head.IsIntact.Should().BeFalse($"a flipped anchor byte at position {pos} must fail closed");
                head.Status.Should().Be(HeadIntegrityStatus.AnchorMismatch, $"position {pos}");

                // The minimal corruption too: one lone bit of the same byte (a different bit at each position, so all
                // eight bit offsets are covered). The stored anchor is compared as one whole blob, so any change inside
                // byte `pos` is a mismatch exactly as the whole-byte flip is; this keeps the lone-bit case explicit.
                var bit = pos * 8 + pos % 8;
                SqliteRaw.WriteHeadAnchorBlob(factory, Corrupt.FlipBitAt(pristine.Anchor, bit));
                store.VerifyHead().IsIntact.Should().BeFalse($"a single bit flip at bit {bit} must fail closed");

                SqliteRaw.WriteHeadAnchorBlob(factory, pristine.Anchor); // restore for the next position
                store.VerifyHead().IsIntact.Should().BeTrue($"restoring position {pos} returns to intact");
            }
        }
    }

    [Fact]
    [Trait("Category", "Release")] // 10 s on the Mac, suite of 2026-11-09
    public void Truncating_the_anchor_MAC_to_any_shorter_length_is_caught()
    {
        var (path, factory, store) = NewStore();
        using var _ = path;
        using (store)
        {
            for (var i = 1; i <= 5; i++)
                store.Append(Data(i));
            var pristine = SqliteRaw.ReadHeadAnchor(factory);

            // A wrong-length stored anchor (partial write / splice) must never compare equal to the fixed-width
            // recomputed MAC — VerifyHead reports broken, never intact, and never throws.
            for (var len = 0; len < pristine.Anchor.Length; len++)
            {
                SqliteRaw.WriteHeadAnchorBlob(factory, Corrupt.TruncateTo(pristine.Anchor, len));

                var verdict = (HeadVerification?)null;
                var act = () => verdict = store.VerifyHead();
                act.Should().NotThrow($"a length-{len} anchor is a verdict, not a crash");
                verdict!.IsIntact.Should().BeFalse($"a length-{len} anchor must fail closed");

                SqliteRaw.WriteHeadAnchorBlob(factory, pristine.Anchor);
            }
        }
    }

    [Fact]
    public void Flipping_any_single_byte_of_the_head_rows_chain_hash_is_caught_at_every_position()
    {
        var (path, factory, store) = NewStore();
        using var _ = path;
        using (store)
        {
            for (var i = 1; i <= 5; i++)
                store.Append(Data(i));
            var pristineHeadHash = store.ChainHashAt(5)!;
            store.VerifyHead().IsIntact.Should().BeTrue();

            for (var pos = 0; pos < pristineHeadHash.Length; pos++)
            {
                var corrupted = Corrupt.FlipByteAt(pristineHeadHash, pos);
                SqliteRaw.WriteChainHash(factory, 5, corrupted);

                var head = store.VerifyHead();
                // The anchor was computed over the REAL head hash; recomputing it from the altered head hash
                // (same sequence) no longer matches the stored anchor — an AnchorMismatch at every byte position.
                head.IsIntact.Should().BeFalse($"a flipped head-hash byte at position {pos} must fail closed");
                head.Status.Should().Be(HeadIntegrityStatus.AnchorMismatch, $"position {pos}");

                SqliteRaw.WriteChainHash(factory, 5, pristineHeadHash);
                store.VerifyHead().IsIntact.Should().BeTrue($"restoring position {pos} returns to intact");
            }
        }
    }
}
