using Metatron.Testing;

namespace Metatron.Tests;

/// <summary>In-memory doubles: deterministic clock/ids, in-memory log/config/keys, in-memory event log.</summary>
public sealed class InMemoryDoublesTests
{
    [Fact]
    public void ManualClock_starts_fixed_and_advances_on_demand()
    {
        var start = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new ManualClock(start);

        clock.UtcNow.Should().Be(start);
        clock.Advance(TimeSpan.FromMinutes(5));
        clock.UtcNow.Should().Be(start.AddMinutes(5));
    }

    [Fact]
    public void MonotonicIdGenerator_increments_with_its_prefix()
    {
        var ids = new MonotonicIdGenerator("id-");
        ids.NewId().Should().Be("id-1");
        ids.NewId().Should().Be("id-2");
    }

    [Fact]
    public void InMemoryEventLog_assigns_monotonic_sequences_and_replays_in_order()
    {
        var log = new InMemoryEventLog(new ManualClock(default), new MonotonicIdGenerator());

        log.Append(new EventData { StreamId = "s", Kind = "k", Payload = "{}", SchemaVersion = 1 }).Sequence.Should().Be(1);
        log.Append(new EventData { StreamId = "s", Kind = "k", Payload = "{}", SchemaVersion = 1 }).Sequence.Should().Be(2);

        log.ReadFrom(0).Select(e => e.Sequence).Should().Equal(1L, 2L);
        log.ReadFrom(1).Select(e => e.Sequence).Should().Equal(2L);
    }

    [Fact]
    public void InMemoryConfigStore_round_trips_values()
    {
        var config = new InMemoryConfigStore();

        config.TryGet("missing", out _).Should().BeFalse();
        config.Set("db.path", "/tmp/x.db");
        config.TryGet("db.path", out var value).Should().BeTrue();
        value.Should().Be("/tmp/x.db");
    }

    [Fact]
    public void InMemoryKeyProvider_is_deterministic_and_stable_per_name()
    {
        var provider = new InMemoryKeyProvider();

        var key = provider.GetOrCreateKey("db");
        key.Should().HaveCount(32);
        provider.GetOrCreateKey("db").Should().Equal(key);                  // stable per name
        provider.GetOrCreateKey("other").Should().NotEqual(key);            // name-separated
        new InMemoryKeyProvider().GetOrCreateKey("db").Should().Equal(key); // reproducible across instances
    }

    [Fact]
    public void InMemoryKeyProvider_refuses_an_existing_key_at_another_size_like_every_real_provider()
    {
        var provider = new InMemoryKeyProvider();
        provider.GetOrCreateKey("db", sizeInBytes: 32);

        var resized = () => provider.GetOrCreateKey("db", sizeInBytes: 16);

        resized.Should().Throw<System.Security.Cryptography.CryptographicException>().WithMessage("*'db' is 32 bytes but 16*");
    }
}
