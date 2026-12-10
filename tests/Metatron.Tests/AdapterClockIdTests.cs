using Metatron.Sqlite;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// The production adapter time/identity ports (ADR-0024): real <c>IClock</c>/<c>IIdGenerator</c>
/// implementations so a consumer needn't hand-write them. They live in the adapter (the core still bans
/// wall-clock / <c>Guid.NewGuid</c>); determinism for replay still comes from the Metatron.Testing doubles.
/// </summary>
public sealed class AdapterClockIdTests
{
    [Fact]
    public void SystemClock_returns_a_recent_utc_instant()
    {
        var before = DateTimeOffset.UtcNow;
        var now = new SystemClock().UtcNow;
        var after = DateTimeOffset.UtcNow;

        now.Offset.Should().Be(TimeSpan.Zero);
        now.Should().BeOnOrAfter(before).And.BeOnOrBefore(after);
    }

    [Fact]
    public void GuidIdGenerator_mints_unique_version_7_ids()
    {
        var generator = new GuidIdGenerator();
        var ids = Enumerable.Range(0, 1000).Select(_ => generator.NewId()).ToList();

        ids.Should().OnlyHaveUniqueItems();
        ids.Should().AllSatisfy(id =>
        {
            Guid.TryParse(id, out var parsed).Should().BeTrue();
            // Version 7 carries a millisecond timestamp in its leading bits, the right shape for event ids. Order
            // WITHIN one millisecond is not guaranteed by Guid.CreateVersion7, so this test asserts the version and
            // uniqueness, not order.
            parsed.Version.Should().Be(7);
        });
    }

    [Fact]
    public void The_adapter_ports_wire_a_working_store_with_one_line()
    {
        using var path = new TempDbPath();
        using var store = new SqliteEventStore(
            new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true }),
            new SystemClock(),
            new GuidIdGenerator());

        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        var envelope = store.Append(new EventData { StreamId = "s", Kind = "k.v1", Payload = """{"n":1}""", SchemaVersion = 1 });

        Guid.TryParse(envelope.Id, out _).Should().BeTrue("the production id generator mints GUID ids");
        envelope.OccurredAt.Should().BeOnOrAfter(before).And.BeOnOrBefore(DateTimeOffset.UtcNow.AddSeconds(1));
        store.ReadFrom(0).Should().ContainSingle();
    }
}
