using Metatron.Sqlite;
using Metatron.Testing;
using Metatron.Tests.Fakes;
using Microsoft.Data.Sqlite;

namespace Metatron.Tests;

/// <summary>
/// Migrations (Metatron ADR-0001): ordered, user_version-tracked, idempotent, each in its own transaction (a failing
/// migration leaves the database at the last good one), and safe under concurrent migrators.
/// </summary>
public sealed class SqliteMigratorTests
{
    private static readonly string[] Migrations =
    [
        "CREATE TABLE a (x);",
        "CREATE TABLE b (y);",
    ];

    [Fact]
    public void Migrate_applies_pending_migrations_and_bumps_user_version()
    {
        using var path = new TempDbPath();
        using var conn = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true }).Open();

        SqliteMigrator.Migrate(conn, Migrations);

        UserVersion(conn).Should().Be(2);
        TableExists(conn, "a").Should().BeTrue();
        TableExists(conn, "b").Should().BeTrue();
    }

    [Fact]
    public void Migrate_is_idempotent_on_re_run()
    {
        using var path = new TempDbPath();
        using var conn = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true }).Open();

        SqliteMigrator.Migrate(conn, Migrations);
        SqliteMigrator.Migrate(conn, Migrations); // no-op: nothing above user_version 2

        UserVersion(conn).Should().Be(2);
    }

    [Fact]
    public void A_failing_brand_new_database_batch_rolls_back_whole_to_version_zero()
    {
        // Case C11: the store's single-transaction schema creation (ADR-0102) leaves no partial schema and no false
        // cursor. A failing later migration must undo the earlier ones in the batch too.
        using var path = new TempDbPath();
        using var conn = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true }).Open();
        string[] migrations = ["CREATE TABLE first_table (a INTEGER);", "CREATE TABLE second_table (b INTEGER);", "CREATE TABLE third_table (not valid sql here"];

        var migrate = () => SqliteMigrator.Migrate(conn, migrations, requireKnownVersion: static _ => { }, onMigrationApplied: null, batchFreshSchema: true);
        migrate.Should().Throw<SqliteException>();

        SqliteMigrator.GetUserVersion(conn).Should().Be(0, "a batch that failed commits no cursor");
        TableExists(conn, "first_table").Should().BeFalse("the earlier migrations in the batch roll back with the failing one");
        TableExists(conn, "second_table").Should().BeFalse();
    }

    [Fact]
    public void Concurrent_stores_opening_a_brand_new_log_both_get_one_whole_schema()
    {
        // Case C11: under the batched fresh-schema path two openers still decide the version under the write lock, so
        // one creates the schema and the other waits and finds it, with no duplicate-table failure.
        using var path = new TempDbPath();
        var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 9, 0, 0, 0, TimeSpan.Zero));
        Parallel.For(0, 4, _ =>
        {
            try
            {
                using var store = new SqliteEventStore(
                    new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true }),
                    clock, new MonotonicIdGenerator());
                store.ReadFrom(0).Should().BeEmpty();
            }
            catch (Exception ex)
            {
                failures.Enqueue(ex);
            }
        });

        failures.Should().BeEmpty();
    }

    [Fact]
    public void Concurrent_migrators_on_the_same_database_apply_each_migration_exactly_once()
    {
        // Were user_version read only UNLOCKED before the migration loop, two processes opening the same fresh
        // database would both see version 0 and both replay every migration — the second's plain CREATE TABLE would
        // then throw "table already exists". The migrator re-reads user_version under an IMMEDIATE write lock, so
        // contending migrators serialize and each migration runs exactly once. Independent connections to one file
        // are independent writers from SQLite's locking view — a faithful in-process stand-in for the cross-process race.
        using var path = new TempDbPath();
        var factory = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true });

        const int workers = 4;
        using var ready = new Barrier(workers);
        var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

        var threads = new Thread[workers];
        for (var i = 0; i < workers; i++)
        {
            threads[i] = new Thread(() =>
            {
                try
                {
                    using var conn = factory.Open();
                    ready.SignalAndWait();          // release all workers together to force write-lock contention
                    SqliteMigrator.Migrate(conn, Migrations);
                }
                catch (Exception ex)
                {
                    failures.Enqueue(ex);
                }
            });
        }

        foreach (var t in threads)
            t.Start();
        foreach (var t in threads)
            t.Join();

        failures.Should().BeEmpty("concurrent migrators must serialize on the IMMEDIATE write lock, never double-applying a migration");

        using var check = factory.Open();
        UserVersion(check).Should().Be(2);
        TableExists(check, "a").Should().BeTrue();
        TableExists(check, "b").Should().BeTrue();
    }

    [Fact]
    public void A_failing_migration_rolls_back_whole_and_leaves_the_database_at_the_last_good_migration()
    {
        // The second script creates its table and THEN fails. Each migration runs in its own transaction, so the
        // failure takes the half-applied DDL with it: no table b, and user_version still names migration 1.
        using var path = new TempDbPath();
        using var conn = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true }).Open();
        string[] migrations =
        [
            "CREATE TABLE a (x);",
            "CREATE TABLE b (y); THIS IS NOT SQL;",
        ];

        var act = () => SqliteMigrator.Migrate(conn, migrations);

        act.Should().Throw<SqliteException>().WithMessage("*syntax error*");
        UserVersion(conn).Should().Be(1, "the cursor stops at the last migration that committed");
        TableExists(conn, "a").Should().BeTrue("the first migration committed on its own");
        TableExists(conn, "b").Should().BeFalse("the failed migration's CREATE TABLE rolled back with it");
    }

    [Fact]
    public void Migrate_refuses_a_null_connection_or_migration_list_naming_it()
    {
        using var path = new TempDbPath();
        using var conn = new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = path.DbFile, Pooling = false, AllowUnencryptedAtRest = true }).Open();

        ((Action)(() => SqliteMigrator.Migrate(null!, Migrations))).Should().Throw<ArgumentNullException>().WithParameterName("connection");
        ((Action)(() => SqliteMigrator.Migrate(conn, null!))).Should().Throw<ArgumentNullException>().WithParameterName("migrations");
    }

    private static int UserVersion(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool TableExists(SqliteConnection conn, string name)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
        cmd.Parameters.AddWithValue("$name", name);
        return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0;
    }
}
