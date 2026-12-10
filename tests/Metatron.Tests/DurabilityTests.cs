using Metatron.Sqlite;
using Metatron.Tests.Fakes;

namespace Metatron.Tests;

/// <summary>
/// Durability characterization (ADR-0028). The adapter opens WAL connections with an EXPLICIT,
/// power-loss-durable <c>synchronous</c> level rather than relying on the native bundle's compile default —
/// the docs promise "blocks until durable" / "per-commit fsync", which only holds at FULL/EXTRA (NORMAL does
/// not fsync the WAL on commit). These pin the configured value so it cannot silently drift.
/// </summary>
public sealed class DurabilityTests
{
    private static long Pragma(SqliteDatabaseOptions options, string pragma) =>
        SqliteRaw.PragmaInt64(new SqliteConnectionFactory(options), pragma);

    [Fact]
    public void Opened_connections_use_WAL_with_a_power_loss_durable_synchronous_level()
    {
        using var path = new TempDbPath();
        var options = new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true };

        var factory = new SqliteConnectionFactory(options);
        SqliteRaw.PragmaText(factory, "PRAGMA journal_mode;").Should().Be("wal");
        // synchronous: 0=OFF, 1=NORMAL, 2=FULL, 3=EXTRA. The default must fsync the WAL on commit (>= FULL).
        SqliteRaw.PragmaInt64(factory, "PRAGMA synchronous;")
            .Should().BeGreaterThanOrEqualTo(2, "an audit-trail kernel must be power-loss durable on commit");
    }

    [Fact]
    public void The_synchronous_level_is_configurable()
    {
        using var path = new TempDbPath();

        // Explicitly requesting NORMAL must be honored (1), proving the option flows through to the PRAGMA.
        Pragma(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true, Synchronous = SqliteSynchronous.Normal }, "PRAGMA synchronous;")
            .Should().Be(1);
    }

    [Fact]
    public void FullFsync_is_on_by_default()
    {
        using var path = new TempDbPath();
        // PRAGMA fullfsync reads back 1 on every opened connection by default. On macOS this is the
        // F_FULLFSYNC barrier (a real platter flush at synchronous=FULL — measured ~4.3 ms vs ~69 us without);
        // on Linux/Windows it is an inert no-op, but the applied flag is witnessed here on any OS so it cannot
        // silently drift off and quietly weaken macOS durability.
        Pragma(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true }, "PRAGMA fullfsync;")
            .Should().Be(1, "macOS power-loss durability must be on by default");
    }

    [Fact]
    public void FullFsync_can_be_turned_off()
    {
        using var path = new TempDbPath();
        // The escape hatch: a consumer trading macOS durability for append throughput sets FullFsync = false.
        Pragma(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true, FullFsync = false }, "PRAGMA fullfsync;")
            .Should().Be(0);
    }
}
