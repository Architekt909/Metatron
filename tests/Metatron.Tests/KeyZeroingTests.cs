using System.Reflection;
using System.Security.Cryptography;
using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// ADR-0038 — plaintext key material (the chain HMAC key, the payload master key,
/// and cached unwrapped per-stream data keys) is zeroed in memory when the store is disposed, instead of
/// lingering in the GC heap (recoverable from a process dump / page file) for the process lifetime. The store
/// holds a PRIVATE CLONE of each provider key (so disposing it never wipes the array the provider owns and may
/// hand to another store), then zeroes that clone on dispose. The zeroing of the store's private copy has no
/// black-box observable, so it is verified white-box via reflection on the internal field; the
/// provider-array-untouched half IS observable and is asserted directly.
/// </summary>
public sealed class KeyZeroingTests
{
    private static readonly DateTimeOffset Origin = new(2026, 6, 16, 0, 0, 0, TimeSpan.Zero);

    private static EventData Note(string stream, string payload) =>
        new() { StreamId = stream, Kind = "secret.note", Payload = payload, SchemaVersion = 1 };

    private static SqliteDatabaseOptions Options(string dbFile) =>
        new() { DataSource = dbFile, Pooling = false, AllowUnencryptedAtRest = true };

    // Reads a private byte[] field off the store — the only way to witness that the store's OWN key copy was
    // zeroed (it is private and, by design, distinct from the provider's array). Legitimate white-box check for
    // a security invariant with no black-box observable.
    private static byte[]? PrivateKey(SqliteEventStore store, string field) =>
        (byte[]?)typeof(SqliteEventStore).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(store);

    [Fact]
    public void The_chain_key_clone_is_zeroed_on_dispose_without_wiping_the_providers_array()
    {
        using var path = new TempDbPath();
        var chainProvider = new InMemoryKeyProvider();
        var providerArray = chainProvider.GetOrCreateKey("metatron-chain", 32);
        var providerSnapshot = (byte[])providerArray.Clone(); // what the provider's array should still equal after

        var store = new SqliteEventStore(
            new SqliteConnectionFactory(Options(path.DbFile)), new ManualClock(Origin), new MonotonicIdGenerator(),
            chainKeyProvider: chainProvider);
        store.Append(Note("s", "{}"));

        // Before dispose: the store's private clone holds the key (non-zero) and is a DIFFERENT array than the
        // provider's (cloned, so zeroing it can't wipe the provider).
        var storeKey = PrivateKey(store, "_chainKey");
        storeKey.Should().NotBeNull();
        storeKey!.Should().NotBeEquivalentTo(new byte[storeKey.Length]);
        ReferenceEquals(storeKey, providerArray).Should().BeFalse("the store must clone the provider's key, not alias it");

        store.Dispose();

        // After dispose: the store's clone is zeroed...
        storeKey.Should().OnlyContain(b => b == 0, "the store's chain-key copy must be zeroed in memory after dispose");
        // ...and the PROVIDER's array is untouched, so the provider can still serve the key to another store.
        providerArray.Should().Equal(providerSnapshot, "zeroing the store's copy must not wipe the provider's key array");
    }

    [Fact]
    public void The_payload_master_key_clone_is_zeroed_on_dispose_without_wiping_the_providers_array()
    {
        using var path = new TempDbPath();
        var payloadProvider = new InMemoryKeyProvider();
        var providerArray = payloadProvider.GetOrCreateKey("metatron-payload-master", 32);
        var providerSnapshot = (byte[])providerArray.Clone();

        var store = new SqliteEventStore(
            new SqliteConnectionFactory(Options(path.DbFile)), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: payloadProvider);
        store.Append(Note("s", """{"secret":"value"}"""));

        var storeKey = PrivateKey(store, "_payloadMasterKey");
        storeKey.Should().NotBeNull();
        storeKey!.Should().NotBeEquivalentTo(new byte[storeKey.Length]);

        store.Dispose();

        storeKey.Should().OnlyContain(b => b == 0, "the store's payload master-key copy must be zeroed after dispose");
        providerArray.Should().Equal(providerSnapshot, "zeroing the store's copy must not wipe the provider's key array");
    }

    [Fact]
    public void Cached_unwrapped_data_keys_are_cleared_on_dispose_but_the_persisted_wrapped_key_survives()
    {
        // The per-stream data key is store-minted and cached unwrapped. Dispose zeroes + clears that cache. The
        // persisted wrapped key in the DB must be untouched, so re-opening still reads the payload — proving we
        // cleared the in-MEMORY cache, not the stored key. That ClearAndZero zeroes each key it drops is asserted
        // on the cache itself below.
        using var path = new TempDbPath();
        const string payload = """{"card":"4111-1111-1111-1111"}""";

        var store = new SqliteEventStore(
            new SqliteConnectionFactory(Options(path.DbFile)), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new InMemoryKeyProvider());
        store.Append(Note("alpha", payload));
        store.ReadFrom(0)[0].Payload.Should().Be(payload); // populates the data-key cache
        var cache = (DataKeyCache)typeof(SqliteEventStore)
            .GetField("_dataKeys", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(store)!;
        cache.Count.Should().BeGreaterThan(0, "precondition: the read cached the stream's data key");

        store.Dispose();

        cache.Count.Should().Be(0, "dispose must drop every cached unwrapped data key");

        // Re-open with a fresh provider deriving the same master key: the persisted wrapped key still unwraps,
        // so the payload reads back — Dispose zeroed the in-memory cache, not the stored wrapped key.
        using var reopened = new SqliteEventStore(
            new SqliteConnectionFactory(Options(path.DbFile)), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new InMemoryKeyProvider());
        reopened.ReadFrom(0)[0].Payload.Should().Be(payload);
    }


    // ---- ADR-0067: bounded LRU data-key cache + eviction zeroing -------------------------------------------

    [Fact]
    public void DataKeyCache_evicts_and_zeros_the_least_recently_used_key()
    {
        // The cache TAKES OWNERSHIP of the array passed to Set, so the test's reference IS the canonical stored
        // array — exactly what eviction zeros. At capacity 1, the second Set evicts the first key and must scrub
        // its bytes (ADR-0038 hygiene on eviction; otherwise the key leaks back into the heap).
        var cache = new DataKeyCache(capacity: 1);
        var evicted = RandomNumberGenerator.GetBytes(32);
        cache.Set("a", evicted);
        cache.Set("b", RandomNumberGenerator.GetBytes(32)); // capacity 1 → "a" is evicted and zeroed

        evicted.Should().OnlyContain(b => b == 0, "an evicted data key must be zeroed, never left in the heap (ADR-0067/ADR-0038)");
        cache.Count.Should().Be(1);
    }

    [Fact]
    public void DataKeyCache_zeros_the_previous_key_when_a_scope_is_overwritten()
    {
        // Overwriting a scope (re-mint, or a shred poison) must scrub the OLD bytes too — the same hygiene as
        // eviction, since the cache owned that array and clone-on-handout means no reader holds it.
        var cache = new DataKeyCache(capacity: 4);
        var first = RandomNumberGenerator.GetBytes(32);
        cache.Set("a", first);
        cache.Set("a", RandomNumberGenerator.GetBytes(32)); // overwrite

        first.Should().OnlyContain(b => b == 0, "the previous key bytes must be zeroed on overwrite");
    }

    [Fact]
    public void DataKeyCache_never_exceeds_its_capacity_and_hands_out_clones()
    {
        const int capacity = 8;
        const int scopes = 100;
        var cache = new DataKeyCache(capacity);
        for (var i = 0; i < scopes; i++)
            cache.Set("scope-" + i, RandomNumberGenerator.GetBytes(32));

        cache.Count.Should().Be(capacity, "the LRU must bound the cache regardless of how many scopes are touched");
        // With no reads in between, recency is insertion order, so exactly the last eight scopes survive.
        Enumerable.Range(0, scopes).Where(i => cache.TryGet("scope-" + i, out _))
            .Should().Equal(Enumerable.Range(scopes - capacity, capacity));

        // Clone-on-handout: the array returned is NOT the canonical stored array (so zeroing the cache's copy
        // on eviction/dispose can never corrupt a reader that already fetched the key).
        var stored = RandomNumberGenerator.GetBytes(32);
        cache.Set("k", stored);
        cache.TryGet("k", out var handed).Should().BeTrue();
        ReferenceEquals(handed, stored).Should().BeFalse("the cache must hand out a CLONE, not the canonical array");
        handed.Should().Equal(stored);
    }

    [Fact]
    public void DataKeyCache_a_read_makes_a_key_most_recently_used_so_eviction_skips_it()
    {
        // Least-RECENTLY-used, not first-in-first-out: reading "a" after "b" was stored makes "b" the eviction victim.
        var cache = new DataKeyCache(capacity: 2);
        var keyA = RandomNumberGenerator.GetBytes(32);
        var expectedA = (byte[])keyA.Clone();
        var keyB = RandomNumberGenerator.GetBytes(32);
        cache.Set("a", keyA);
        cache.Set("b", keyB);
        cache.TryGet("a", out _).Should().BeTrue();

        cache.Set("c", RandomNumberGenerator.GetBytes(32));

        cache.TryGet("b", out _).Should().BeFalse("b was least recently used, so it is the one evicted");
        keyB.Should().OnlyContain(b => b == 0, "the evicted key is zeroed");
        cache.TryGet("a", out var survivor).Should().BeTrue("reading a made it most recently used");
        survivor.Should().Equal(expectedA);
    }

    [Fact]
    public void DataKeyCache_Remove_zeros_and_drops_the_key_and_ignores_an_absent_scope()
    {
        var cache = new DataKeyCache(capacity: 4);
        var removed = RandomNumberGenerator.GetBytes(32);
        cache.Set("a", removed);
        cache.Set("b", RandomNumberGenerator.GetBytes(32));

        cache.Remove("a");
        cache.Remove("never-cached");

        removed.Should().OnlyContain(b => b == 0, "a removed key is zeroed, never left in the heap");
        cache.TryGet("a", out _).Should().BeFalse();
        cache.Count.Should().Be(1, "only the removed scope is dropped");
    }

    [Fact]
    public void DataKeyCache_ClearAndZero_zeros_every_key_and_empties_the_cache()
    {
        var cache = new DataKeyCache(capacity: 4);
        byte[][] keys = [RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32)];
        for (var i = 0; i < keys.Length; i++)
            cache.Set("scope-" + i, keys[i]);
        cache.Set("shredded", null);

        cache.ClearAndZero();

        keys.Should().OnlyContain(key => key.All(b => b == 0), "every cached key is zeroed");
        cache.Count.Should().Be(0);
    }

    [Fact]
    public void DataKeyCache_a_shredded_tombstone_is_a_hit_with_no_key_and_counts_against_the_bound()
    {
        // A null key records a shredded scope: distinct from absent (TryGet hits), it holds no key, and it takes a
        // slot like any entry, so a storm of shredded scopes cannot grow the cache past its bound.
        var cache = new DataKeyCache(capacity: 2);
        cache.Set("shredded", null);

        cache.TryGet("shredded", out var key).Should().BeTrue("a tombstone is a hit, not a miss");
        key.Should().BeNull("a shredded scope has no key to hand out");

        cache.Set("a", RandomNumberGenerator.GetBytes(32));
        cache.Set("b", RandomNumberGenerator.GetBytes(32));

        cache.Count.Should().Be(2);
        cache.TryGet("shredded", out _).Should().BeFalse("the tombstone was least recently used, so it was evicted");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void DataKeyCache_refuses_a_non_positive_capacity(int capacity)
    {
        var act = () => new DataKeyCache(capacity);

        act.Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("capacity");
    }

    [Fact]
    public void A_handed_out_key_survives_an_eviction_that_zeros_the_canonical_key()
    {
        // The DETERMINISTIC proof of clone-on-handout safety (the use-after-zero guard). A caller fetches a key
        // (TryGet) and keeps using it after releasing the gate; concurrently the cache evicts that scope and
        // zeros its CANONICAL array. Because TryGet handed out a CLONE, the caller's copy is untouched — so a
        // real read decrypting after the gate is released can never be corrupted by a concurrent eviction.
        var cache = new DataKeyCache(capacity: 1);
        var canonical = RandomNumberGenerator.GetBytes(32);
        var expected = (byte[])canonical.Clone();
        cache.Set("a", canonical);                  // cache owns `canonical`

        cache.TryGet("a", out var handed).Should().BeTrue();
        cache.Set("b", RandomNumberGenerator.GetBytes(32)); // evicts "a" → zeros `canonical`

        canonical.Should().OnlyContain(b => b == 0, "the evicted CANONICAL key is zeroed");
        handed.Should().Equal(expected, "but the handed-out CLONE the caller is still using is untouched");
        ReferenceEquals(handed, canonical).Should().BeFalse();
    }

    [Fact]
    public void A_concurrent_eviction_does_not_corrupt_an_in_flight_read()
    {
        // The use-after-zero regression (the reason for clone-on-handout): the store fetches a data key under
        // the key gate, RELEASES it, then decrypts. At capacity 1 with two hot scopes, every read of one scope
        // evicts (and zeros) the other's cached key — which would corrupt a concurrent decrypt if the cache had
        // handed out its canonical array. With clone-on-handout, every read must still decrypt correctly and
        // never throw. (RED if GetDataKeyForRead returned the cached array directly; GREEN with the clone.)
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions
        {
            DataSource = path.DbFile,
            Pooling = false,
            AllowUnencryptedAtRest = true,
            DataKeyCacheCapacity = 1, // force cross-eviction on every alternating-scope read
        };

        const string payloadA = """{"a":"4111-1111-1111-1111"}""";
        const string payloadB = """{"b":"5555-5555-5555-4444"}""";
        using var store = new SqliteEventStore(
            new SqliteConnectionFactory(options), new ManualClock(Origin), new MonotonicIdGenerator(),
            payloadKeyProvider: new InMemoryKeyProvider());
        store.Append(Note("alpha", payloadA)); // sequence 1
        store.Append(Note("beta", payloadB));  // sequence 2

        var failures = 0;
        var mismatches = 0;
        Parallel.For(0, 200, _ =>
        {
            try
            {
                var read = store.ReadFrom(0);
                // Both payloads must decrypt to their exact originals — never a zeroed-key garble or tag failure.
                if (read.Count != 2 || read[0].Payload != payloadA || read[1].Payload != payloadB)
                    Interlocked.Increment(ref mismatches);
            }
            catch (CryptographicException)
            {
                Interlocked.Increment(ref failures); // a use-after-zero would surface as a tag mismatch here
            }
        });

        failures.Should().Be(0, "clone-on-handout must keep an in-flight decrypt safe from a concurrent eviction");
        mismatches.Should().Be(0, "every concurrent read must decrypt to the exact original payload");
    }
}
