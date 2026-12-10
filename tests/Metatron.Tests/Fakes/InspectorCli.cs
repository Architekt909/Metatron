using System.Runtime.CompilerServices;
using Metatron.Sqlite;
using Metatron.Testing;

namespace Metatron.Tests.Fakes;

/// <summary>
/// Drives the <c>metatron</c> inspector in-process through <c>Program.Run</c>, the entry point the dotnet tool host
/// calls, with its own writers so parallel test classes cannot mix output. Also builds the databases the inspector
/// tests run it against: fresh stores, and damaged databases made from a temporary copy, never a committed binary.
/// The exit codes the tests expect are the tool's own <c>Metatron.Tool.ExitCode</c> constants.
/// </summary>
internal static class InspectorCli
{
    /// <summary>The <c>occurred_at</c> of the first event <see cref="SeedStore"/> appends; the clock never moves.</summary>
    internal static readonly DateTimeOffset Origin = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    internal static (int ExitCode, string Stdout, string Stderr) Run(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exit = Tool.Program.Run(args, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    /// <summary>
    /// Creates a database at <paramref name="dbFile"/> holding <paramref name="count"/> events, all in stream "a" with
    /// kind "t.v1" and payload <c>{"n":i}</c> for i = 1 to <paramref name="count"/>, so event i has sequence i. It is
    /// encrypted under <paramref name="password"/> when one is given and plaintext at rest otherwise, and its hash
    /// chain is keyed when <paramref name="chainKeyProvider"/> is given. The store is closed before this returns, so
    /// the inspector sees a checkpointed file. Returns a factory over the database, for damaging it with
    /// <see cref="SqliteRaw"/>.
    /// </summary>
    internal static SqliteConnectionFactory SeedStore(string dbFile, int count, string? password = null, IKeyProvider? chainKeyProvider = null)
    {
        var factory = password is null
            ? PlaintextFactory(dbFile)
            : new SqliteConnectionFactory(new SqliteDatabaseOptions { DataSource = dbFile, Password = password, Pooling = false });
        using var store = new SqliteEventStore(factory, new ManualClock(Origin), new MonotonicIdGenerator(), chainKeyProvider: chainKeyProvider);
        for (var i = 1; i <= count; i++)
            store.Append(new EventData { StreamId = "a", Kind = "t.v1", Payload = $$"""{"n":{{i}}}""", SchemaVersion = 1 });
        return factory;
    }

    /// <summary>
    /// Asserts the output carries no sign of an unhandled exception: no stack frame line, no runtime crash banner,
    /// and not the inspector's own last-resort "internal error" line.
    /// </summary>
    internal static void ShouldShowNoStackTrace(string output)
    {
        output.Should().NotContain("   at ", "a stack frame means an exception escaped unclassified");
        output.Should().NotContain("Unhandled exception");
        output.Should().NotContain("internal error", "every damaged input has a documented classification, not the last resort");
    }

    /// <summary>
    /// A temporary copy of one of the committed legacy databases (written by Metatron 0.21.2: 66 events in stream
    /// "s", plaintext at rest, rollback-journal mode, no head anchor), for a test to damage.
    /// </summary>
    internal static TempDbPath CopyOfLegacyFixture(string fixtureName)
    {
        var fixture = Path.Combine(FixtureDirectory(), fixtureName);
        File.Exists(fixture).Should().BeTrue($"the legacy fixture {fixtureName} is committed");
        var copy = new TempDbPath();
        File.Copy(fixture, copy.DbFile, overwrite: true);
        return copy;
    }

    /// <summary>A factory over a plaintext database, for damaging it with raw SQL through <see cref="SqliteRaw"/>.</summary>
    internal static SqliteConnectionFactory PlaintextFactory(string dbFile) =>
        new(new SqliteDatabaseOptions { DataSource = dbFile, Pooling = false, AllowUnencryptedAtRest = true });

    /// <summary>
    /// Rebuilds the events table without its NOT NULL constraints, so a test can store a NULL the store never writes.
    /// CREATE TABLE ... AS SELECT copies every row and column but no constraint, index or key.
    /// </summary>
    internal const string LoosenEventsTable =
        """
        CREATE TABLE events_loose AS SELECT * FROM events;
        DROP TABLE events;
        ALTER TABLE events_loose RENAME TO events;
        """;

    /// <summary>
    /// Rewinds a current database to the schema migration #5 leaves (before the chain_hash column of #6), by
    /// structurally undoing every later migration, newest first. The event rows keep every other column, so the
    /// result is the shape of a real pre-0.14 log. SQLite refuses to drop an indexed column, so each index goes
    /// before its column.
    /// </summary>
    internal static void RewindToPreChainSchema(SqliteConnectionFactory factory) =>
        SqliteRaw.Exec(factory,
            """
            DROP TABLE stream_floors;
            DROP TABLE chain_rechain;
            ALTER TABLE snapshots DROP COLUMN state_version;
            DROP INDEX ux_events_stream_idempotency;
            ALTER TABLE events DROP COLUMN idempotency_key;
            DROP INDEX ix_events_correlation;
            DROP TABLE chain_head;
            DROP TABLE stream_keys;
            ALTER TABLE events DROP COLUMN chain_hash;
            PRAGMA user_version = 5;
            """);

    private static string FixtureDirectory([CallerFilePath] string thisFile = "") =>
        Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(thisFile))!, "Fixtures", "LegacyDatabases");
}
