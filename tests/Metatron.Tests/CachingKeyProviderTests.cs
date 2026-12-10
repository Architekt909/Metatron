using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using FluentAssertions;
using Metatron.Sqlite;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Behavioural tests for <see cref="CachingKeyProvider"/> (Metatron ADR-0085): it must memoize a key per name
/// (so the OS keystore unlocks once), hand out independent clones, never cache a failed unlock, forward
/// revocation while invalidating the cached copy, and take ownership of the inner provider on dispose.
/// </summary>
public sealed class CachingKeyProviderTests
{
    // The ceiling on every wait that must complete; it only bounds a genuinely broken build.
    private static readonly TimeSpan HangCeiling = TimeSpan.FromSeconds(60);

    // How long the inner holds its first unlock open for a second caller to arrive. A pass never depends on it: with
    // the cache's gate no second caller can arrive, and the hold simply runs out.
    private static readonly TimeSpan BlockedProbe = TimeSpan.FromMilliseconds(300);

    [Fact]
    public void GetOrCreateKey_memoizes_per_name()
    {
        var inner = new CountingKeyProvider();
        using var cache = new CachingKeyProvider(inner);

        var first = cache.GetOrCreateKey("db");
        var second = cache.GetOrCreateKey("db");
        cache.GetOrCreateKey("hmac");

        inner.CallCount("db").Should().Be(1, "repeated gets for one name must not re-unlock the keystore");
        inner.CallCount("hmac").Should().Be(1);
        first.Should().Equal(second);
    }

    [Fact]
    public void GetOrCreateKey_returns_an_independent_clone_each_call()
    {
        var inner = new CountingKeyProvider();
        using var cache = new CachingKeyProvider(inner);

        var first = cache.GetOrCreateKey("db");
        var snapshot = (byte[])first.Clone();
        CryptographicOperations.ZeroMemory(first); // a caller scrubs the key it received

        var second = cache.GetOrCreateKey("db");
        second.Should().Equal(snapshot, "zeroing a handed-out key must not corrupt the cached master");
        second.Should().NotBeSameAs(first);
        inner.CallCount("db").Should().Be(1);
    }

    [Fact]
    public void GetOrCreateKey_does_not_cache_a_failed_unlock()
    {
        var inner = new CountingKeyProvider { FailNextCall = true };
        using var cache = new CachingKeyProvider(inner);

        var attempt = () => cache.GetOrCreateKey("db");
        attempt.Should().Throw<CryptographicException>("a locked/unreachable keystore surfaces its error");

        var key = cache.GetOrCreateKey("db"); // the keystore is now available — the retry must re-resolve
        key.Should().Equal(inner.StoredKey("db"), "the retry hands out the key the inner resolved on it");
        inner.CallCount("db").Should().Be(2, "a failed unlock must be retried, never poisoned into a permanent failure");
    }

    [Fact]
    public void TryGetKey_after_RevokeKey_reports_absent_and_mints_nothing()
    {
        // ADR-0100, case C3: a lookup shares the revocation-aware cache, so a key revoked here is gone for lookups too.
        var vault = new LookupVault();
        vault.Put("db", RandomNumberGenerator.GetBytes(32));
        using var cache = new CachingKeyProvider(vault.Provider());

        cache.TryGetKey("db", 32, out var before).Should().BeTrue();
        before.Should().HaveCount(32);

        cache.RevokeKey("db");

        cache.TryGetKey("db", 32, out var after).Should().BeFalse("the revoked key must never be served from the cache");
        after.Should().BeNull();
        vault.Mints.Should().Be(0, "a lookup never mints a replacement for a revoked key");
    }

    [Fact]
    public void TryGetKey_caches_neither_a_miss_nor_a_failed_lookup()
    {
        // ADR-0100, case C12: only a validated hit is cached. A restored key is found on the next call, and a transient
        // keystore failure is retried, rather than a reader declaring a repaired project unreadable until it restarts.
        var vault = new LookupVault();
        using var cache = new CachingKeyProvider(vault.Provider());

        cache.TryGetKey("db", 32, out _).Should().BeFalse("nothing is stored yet");
        var restored = RandomNumberGenerator.GetBytes(32);
        vault.Put("db", restored);
        cache.TryGetKey("db", 32, out var found).Should().BeTrue("the key was restored after the miss");
        found.Should().Equal(restored);

        vault.Put("other", RandomNumberGenerator.GetBytes(32));
        vault.FailNextLookup = new CryptographicException("keystore locked");
        var locked = () => cache.TryGetKey("other", 32, out _);
        locked.Should().Throw<CryptographicException>().WithMessage("keystore locked");
        cache.TryGetKey("other", 32, out var retried).Should().BeTrue("a failed lookup is retried, never poisoned");
        retried.Should().Equal(vault.Array("other"));
    }

    [Fact]
    public void CanRevoke_reflects_the_inner_provider()
    {
        new CachingKeyProvider(new CountingKeyProvider(canRevoke: true)).CanRevoke.Should().BeTrue();
        new CachingKeyProvider(new CountingKeyProvider(canRevoke: false)).CanRevoke.Should().BeFalse();
        new CachingKeyProvider(new NonRevocableKeyProvider()).CanRevoke.Should().BeFalse();
    }

    [Fact]
    public void RevokeKey_forwards_to_the_inner_and_invalidates_the_cache()
    {
        var inner = new CountingKeyProvider(canRevoke: true);
        using var cache = new CachingKeyProvider(inner);

        var before = cache.GetOrCreateKey("db");
        inner.CallCount("db").Should().Be(1);

        cache.RevokeKey("db");
        inner.Revoked.Should().ContainSingle().Which.Should().Be("db");

        var after = cache.GetOrCreateKey("db");
        inner.CallCount("db").Should().Be(2, "a revoked key must be dropped from the cache so the next get re-resolves");
        after.Should().NotEqual(before, "the re-resolved key is the fresh one the inner minted after revocation, never the stale cached copy");
    }

    [Fact]
    public void RevokeKey_forwards_even_when_the_inner_cannot_revoke_right_now()
    {
        // The inner IS an IRevocableKeyProvider but reports CanRevoke == false. The cache must FORWARD (so the
        // inner's own authoritative refusal surfaces), never raise its own structural error — matching ScopedKeyProvider.
        var inner = new CountingKeyProvider(canRevoke: false);
        using var cache = new CachingKeyProvider(inner);

        cache.RevokeKey("db");
        inner.Revoked.Should().ContainSingle().Which.Should().Be("db");
    }

    [Fact]
    public void GetOrCreateKey_fails_closed_on_a_cached_key_of_the_wrong_size()
    {
        using var cache = new CachingKeyProvider(new CountingKeyProvider());
        cache.GetOrCreateKey("db", 32);

        var mismatch = () => cache.GetOrCreateKey("db", 64);
        mismatch.Should().Throw<CryptographicException>(
            "a cache hit must refuse a wrong-length key exactly as the unwrapped provider does, not silently return the 32-byte key");
    }

    [Fact]
    public void GetOrCreateKey_validates_its_own_arguments()
    {
        using var cache = new CachingKeyProvider(new CountingKeyProvider());

        // The cache owns these guards (it hits its own state before the inner), so a bad argument fails the same
        // way whether or not the name is already cached — never a raw dictionary error or a silent wrong-size key.
        cache.Invoking(c => c.GetOrCreateKey(null!)).Should().Throw<ArgumentException>();
        cache.Invoking(c => c.GetOrCreateKey("")).Should().Throw<ArgumentException>();
        cache.Invoking(c => c.GetOrCreateKey("db", 0)).Should().Throw<ArgumentOutOfRangeException>();
        cache.Invoking(c => c.GetOrCreateKey("db", -1)).Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Dispose_zeros_the_cached_master_keys()
    {
        var cache = new CachingKeyProvider(new CountingKeyProvider());
        cache.GetOrCreateKey("db");
        var master = CachedMaster(cache, "db"); // the cache's own zeroable copy, held by reference

        master.Should().Contain(b => b != 0, "precondition: the cached master is non-zero before dispose");
        cache.Dispose();
        master.Should().OnlyContain(b => b == 0, "dispose must scrub the cached master in place (ADR-0038), not just drop the reference");
    }

    [Fact]
    public void RevokeKey_zeros_the_invalidated_master()
    {
        using var cache = new CachingKeyProvider(new CountingKeyProvider(canRevoke: true));
        cache.GetOrCreateKey("db");
        var master = CachedMaster(cache, "db");

        master.Should().Contain(b => b != 0);
        cache.RevokeKey("db");
        master.Should().OnlyContain(b => b == 0, "revoke must scrub the invalidated master in place, not merely remove it from the map");
    }

    // Reads the cache's private per-name master array by reference — the only way to witness in-place zeroing
    // (ADR-0038), which has no black-box observable. Matches the white-box approach in KeyZeroingTests.
    private static byte[] CachedMaster(CachingKeyProvider cache, string name)
    {
        var field = typeof(CachingKeyProvider).GetField("_cache", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var cacheMap = (Dictionary<string, byte[]>)field.GetValue(cache)!;
        return cacheMap[name];
    }

    [Fact]
    public void RevokeKey_validates_its_name()
    {
        using var cache = new CachingKeyProvider(new CountingKeyProvider(canRevoke: true));

        cache.Invoking(c => c.RevokeKey(null!)).Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("name");
        cache.Invoking(c => c.RevokeKey("")).Should().Throw<ArgumentException>().Which.ParamName.Should().Be("name");
    }

    [Fact]
    public void A_revoke_whose_inner_destroy_throws_still_drops_the_cached_key()
    {
        // The cached copy is dropped before the destroy is forwarded, so even when the inner's destroy fails the next
        // get re-resolves through the inner instead of serving the cached copy of a key being revoked.
        var inner = new CountingKeyProvider(canRevoke: true);
        using var cache = new CachingKeyProvider(inner);
        cache.GetOrCreateKey("db");
        inner.RevokeThrows = true;

        cache.Invoking(c => c.RevokeKey("db")).Should().Throw<CryptographicException>().WithMessage("keystore refused the destroy (test)");

        var key = cache.GetOrCreateKey("db");
        inner.CallCount("db").Should().Be(2, "the entry was dropped before the failed destroy, so the get re-resolves");
        key.Should().Equal(inner.StoredKey("db"));
    }

    [Fact]
    public void Dispose_over_a_non_disposable_inner_scrubs_and_closes_the_cache()
    {
        var cache = new CachingKeyProvider(new NonRevocableKeyProvider());
        cache.GetOrCreateKey("db");

        cache.Invoking(c => c.Dispose()).Should().NotThrow("an inner that owns nothing disposable is simply not disposed");
        cache.Invoking(c => c.GetOrCreateKey("db")).Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void RevokeKey_on_a_structurally_non_revocable_inner_throws()
    {
        using var cache = new CachingKeyProvider(new NonRevocableKeyProvider());

        var revoke = () => cache.RevokeKey("db");
        revoke.Should().Throw<InvalidOperationException>().WithMessage("*not an IRevocableKeyProvider*");
    }

    [Fact]
    public void Dispose_disposes_the_inner_and_is_idempotent()
    {
        var inner = new CountingKeyProvider();
        var cache = new CachingKeyProvider(inner);
        cache.GetOrCreateKey("db");

        cache.Dispose();
        inner.Disposed.Should().BeTrue("the cache takes ownership of the inner provider");

        cache.Invoking(c => c.Dispose()).Should().NotThrow("dispose is idempotent");
    }

    [Fact]
    public void Using_after_dispose_throws_ObjectDisposedException()
    {
        var cache = new CachingKeyProvider(new CountingKeyProvider());
        cache.Dispose();

        cache.Invoking(c => c.GetOrCreateKey("db")).Should().Throw<ObjectDisposedException>();
        cache.Invoking(c => c.RevokeKey("db")).Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void Constructor_rejects_a_null_inner()
    {
        var construct = () => new CachingKeyProvider(null!);
        construct.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task GetOrCreateKey_unlocks_the_inner_once_per_name_under_concurrent_opens()
    {
        // Every worker announces itself just before it asks the cache, and the inner holds its first unlock until all
        // have announced, then holds it open for a second caller. Every other worker is therefore racing that held
        // unlock: without the cache's miss gate one of them reaches the inner during the hold and the count shows
        // it; with the gate they all wait on the cache and are served the cached key.
        const int workers = 8;
        using var arrived = new CountdownEvent(workers);
        var inner = new CountingKeyProvider { HoldFirstUnlockUntil = arrived }; // the cache owns and disposes it
        using var cache = new CachingKeyProvider(inner);

        var callers = Enumerable.Range(0, workers)
            .Select(_ => Task.Factory.StartNew(
                () =>
                {
                    arrived.Signal();
                    return cache.GetOrCreateKey("db");
                },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))
            .ToArray();
        var all = Task.WhenAll(callers);
        (await Task.WhenAny(all, Task.Delay(HangCeiling))).Should().BeSameAs(all, "every concurrent open completes");
        var keys = await all;

        inner.CallCount("db").Should().Be(1, "the miss gate serializes the first resolve, so the keystore unlocks once");
        keys.Should().OnlyContain(k => k.SequenceEqual(inner.StoredKey("db")), "every concurrent caller gets the one key");
    }

    /// <summary>
    /// A revocable, disposable fake that mints a stable random key per name and counts calls. Counting and minting are
    /// thread-safe, so a concurrency test's count is exact whatever the cache under test does.
    /// </summary>
    private sealed class CountingKeyProvider(bool canRevoke = true) : IRevocableKeyProvider, IDisposable
    {
        private readonly ConcurrentDictionary<string, int> _calls = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte[]> _keys = new(StringComparer.Ordinal);
        private readonly ManualResetEventSlim _secondUnlock = new();

        public bool FailNextCall { get; set; }
        public bool RevokeThrows { get; set; }
        public List<string> Revoked { get; } = [];
        public bool Disposed { get; private set; }

        // When set, the first unlock waits for every caller to arrive, then stays open for up to a probe for a second,
        // concurrent unlock.
        public CountdownEvent? HoldFirstUnlockUntil { get; init; }

        public int CallCount(string name) => _calls.GetValueOrDefault(name);

        public byte[] StoredKey(string name) => (byte[])_keys[name].Clone();

        public byte[] GetOrCreateKey(string name, int sizeInBytes = 32)
        {
            var call = _calls.AddOrUpdate(name, 1, (_, count) => count + 1);
            if (call > 1)
                _secondUnlock.Set();
            else if (HoldFirstUnlockUntil is { } arrivals)
            {
                arrivals.Wait(HangCeiling);
                _secondUnlock.Wait(BlockedProbe);
            }

            if (FailNextCall)
            {
                FailNextCall = false;
                throw new CryptographicException("keystore locked (test)");
            }

            // By reference, as the real in-memory/delegate providers do: the cache clones defensively.
            return _keys.GetOrAdd(name, _ => RandomNumberGenerator.GetBytes(sizeInBytes));
        }

        public bool CanRevoke => canRevoke;

        public void RevokeKey(string name)
        {
            Revoked.Add(name);
            if (RevokeThrows)
                throw new CryptographicException("keystore refused the destroy (test)");
            // A real destroy: the next GetOrCreateKey for this name mints a fresh, unrelated key (the
            // IRevocableKeyProvider contract), so a stale cached copy served after a revoke would be observably wrong.
            _keys.TryRemove(name, out _);
        }

        public void Dispose()
        {
            Disposed = true;
            _secondUnlock.Dispose();
        }
    }

    /// <summary>A provider that is NOT an <see cref="IRevocableKeyProvider"/>, to exercise the fail-loud path.</summary>
    private sealed class NonRevocableKeyProvider : IKeyProvider
    {
        public byte[] GetOrCreateKey(string name, int sizeInBytes = 32) => new byte[sizeInBytes];
    }
}
