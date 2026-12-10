using CsCheck;
using Metatron.Security;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Property / metamorphic invariants over the O(1) head check (Metatron ADR-0025), fuzzed with CsCheck. Each
/// test names the invariant it pins. The head check and the full chain walk must AGREE on the head-anchor
/// verdict (the part VerifyHead is responsible for), and a clean head's (sequence, hash) watermark must always
/// drive a clean incremental verify on an untampered log — the contract a consumer relies on to skip the walk.
/// </summary>
[Trait("Category", "Property")]
public sealed class VerifyHeadPropertyTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static EventData Data(int i) => new()
    {
        StreamId = "s",
        Kind = "test.n.v1",
        Payload = $$"""{"n":{{i}}}""",
        SchemaVersion = 1,
    };

    private static (TempDbPath Path, SqliteConnectionFactory Factory, SqliteEventStore Store) NewStore()
    {
        var path = new TempDbPath();
        // Unencrypted file: the property concerns the keyed CHAIN, not the page cipher, and keying every connection open
        // would dominate the cost of the samples. VerifyHeadTests keeps a page-encrypted keyed case.
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });
        var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: new InMemoryKeyProvider());
        return (path, factory, store);
    }

    [Fact]
    [Trait("Category", "Release")] // 33 s on the Mac, suite of 2026-11-09
    public void Property_VerifyHead_agrees_with_the_full_walk_on_the_head_anchor_under_truncation()
    {
        // INVARIANT: tail truncation is precisely the head anchor's job. For any log of N rows and any retained
        // length r in 0..N, deleting sequence > r leaves a verdict on which VerifyHead.IsIntact EQUALS the full
        // VerifyIntegrity().IsValid — both are clean iff nothing was dropped (r == N), both fail otherwise. The
        // surviving prefix always re-chains, so the ONLY thing that can make the full walk invalid here is the
        // head-anchor check, which is exactly what VerifyHead computes in O(1).
        var gen =
            from count in Gen.Int[1, 14]
            from r in Gen.Int[0, count]
            select (count, r);

        gen.Sample(t =>
        {
            var (count, r) = t;
            var (path, factory, store) = NewStore();
            using var _ = path;
            using (store)
            {
                for (var i = 1; i <= count; i++)
                    store.Append(Data(i));

                SqliteRaw.Exec(factory, $"DELETE FROM events WHERE sequence > {r};");

                var head = store.VerifyHead().IsIntact;
                var full = store.VerifyIntegrity().IsValid;
                // Agreement in BOTH directions, and the expected sign: untouched (r == count) stays valid.
                return head == full && head == (r == count);
            }
        });
    }

    [Fact]
    [Trait("Category", "Release")] // 41 s on the Mac, suite of 2026-11-09
    public void Property_a_clean_head_watermark_always_drives_a_clean_incremental_verify()
    {
        // INVARIANT: on an UNTAMPERED log, the watermark VerifyHead hands back — (HeadSequence, HeadChainHash) —
        // always satisfies a clean VerifyIntegrity(HeadSequence + 1). i.e. the cheap "nothing new to walk" path
        // a consumer takes when the head has not moved is always valid when the log is intact. Also: the
        // watermark hash equals ChainHashAt(HeadSequence), and an incremental verify from ANY point at/below the
        // head is clean too (no tampering anywhere).
        var gen = Gen.Int[1, 16];

        gen.Sample(count =>
        {
            var (path, _, store) = NewStore();
            using var _p = path;
            using (store)
            {
                for (var i = 1; i <= count; i++)
                    store.Append(Data(i));

                var head = store.VerifyHead();
                if (!head.IsIntact || head.HeadSequence != count)
                    return false;
                if (!head.HeadChainHash!.AsSpan().SequenceEqual(store.ChainHashAt(count)))
                    return false;

                // Incremental verify from the watermark frontier (head+1: empty walk over a clean head) is valid,
                // and so is a walk from any earlier point — the whole untampered log recomputes.
                return store.VerifyIntegrity(fromSequence: head.HeadSequence + 1).IsValid
                    && store.VerifyIntegrity(fromSequence: 1).IsValid;
            }
        });
    }

    [Fact]
    [Trait("Category", "Release")] // 55 s on the Mac, suite of 2026-11-09
    public void Property_ChainHashAt_equals_the_full_walk_running_hash_at_every_sequence()
    {
        // INVARIANT: ChainHashAt(k) is exactly the running chain hash a full verify recomputes at row k on an
        // untampered keyed log — proving the accessor returns the genuine committed link, not a stale or
        // off-by-one value. Reproduce the walk independently and compare every cell; the head cell must also
        // equal VerifyHead's watermark hash.
        var gen = Gen.Int[1, 12];

        gen.Sample(count =>
        {
            var (path, _, store) = NewStore();
            using var _p = path;
            using (store)
            {
                var appended = new List<EventEnvelope>();
                for (var i = 1; i <= count; i++)
                    appended.Add(store.Append(Data(i)));

                var key = new InMemoryKeyProvider().GetOrCreateKey(SqliteEventStore.ChainKeyName, ChainHash.Length);
                var previous = ChainHash.Genesis;
                for (var i = 0; i < count; i++)
                {
                    var env = appended[i];
                    var expected = ChainHash.Compute(key, previous, new ChainFrame
                    {
                        Sequence = env.Sequence,
                        Id = env.Id,
                        OccurredAtText = env.OccurredAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                        StreamId = env.StreamId,
                        Kind = env.Kind,
                        PayloadCodec = 0, // small JSON, below the compression threshold => stored verbatim (codec 0)
                        StoredPayload = System.Text.Encoding.UTF8.GetBytes(env.Payload),
                        SchemaVersion = env.SchemaVersion,
                        CorrelationId = env.CorrelationId,
                        CausationId = env.CausationId,
                        Metadata = env.Metadata,
                    });

                    if (!expected.AsSpan().SequenceEqual(store.ChainHashAt(env.Sequence)))
                        return false;
                    previous = expected;
                }

                // previous is now the head's recomputed hash; it must equal the watermark VerifyHead exposes.
                return previous.AsSpan().SequenceEqual(store.VerifyHead().HeadChainHash);
            }
        });
    }
}
