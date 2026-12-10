using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

/// <summary>
/// Applies ordered schema migrations to a SQLite database, tracked by <c>PRAGMA user_version</c>. Migration
/// <c>i</c> (0-based) advances <c>user_version</c> to <c>i + 1</c>; only migrations above the current version
/// run, so it is idempotent. Each migration runs in its own transaction (Metatron ADR-0001).
/// </summary>
public static class SqliteMigrator
{
    /// <summary>
    /// Applies any of <paramref name="migrations"/> not yet recorded in <c>user_version</c>, in order, on an
    /// already-open <paramref name="connection"/>. Each migration runs in its own <c>IMMEDIATE</c> transaction,
    /// re-reading <c>user_version</c> under the write lock, so this is safe to call from several processes
    /// opening the same fresh database concurrently — see the remarks on the internal overload for why.
    /// </summary>
    public static void Migrate(SqliteConnection connection, IReadOnlyList<string> migrations) =>
        Migrate(connection, migrations, requireKnownVersion: static _ => { }, onMigrationApplied: null);

    /// <summary>
    /// Applies any of <paramref name="migrations"/> not yet recorded in <c>user_version</c>, in order, and — when
    /// supplied — invokes <paramref name="onMigrationApplied"/> for each migration it applies, before that
    /// migration's transaction commits, with the migration's resulting <c>user_version</c> and the live
    /// transaction. The hook runs inside the same transaction as the DDL it follows, so a migration that must also
    /// seed a row can make the create and the seed crash-atomic: they commit together or not at all. It is invoked
    /// only for a migration that actually ran on this open, never for one a re-run skips, so it never re-seeds an
    /// already-migrated database. The event store's head-anchor seed relies on both (see
    /// <c>SqliteEventStore.SeedHeadAnchorForMigration</c>). When <paramref name="batchFreshSchema"/> is true and the database
    /// is brand new (<c>user_version</c> 0 under the write lock), every migration runs in that one transaction (ADR-0102):
    /// the schema is created whole or not at all, with one commit instead of one per migration. An existing database
    /// still migrates one transaction at a time, as the public overload always does. Every <c>user_version</c> it reads,
    /// unlocked and under the write lock, goes to <paramref name="requireKnownVersion"/> before it is acted on, so a
    /// caller that refuses a version it does not know refuses it under the lock too, with the transaction rolled back.
    /// </summary>
    internal static void Migrate(
        SqliteConnection connection,
        IReadOnlyList<string> migrations,
        Action<int> requireKnownVersion,
        Action<SqliteConnection, SqliteTransaction, int>? onMigrationApplied,
        bool batchFreshSchema = false)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(migrations);

        // Fast path: an already-migrated database — the overwhelmingly common reopen — needs no write lock at all,
        // just an unlocked PRAGMA read. This read is a hint only; the authoritative decision below is under the lock.
        var unlocked = GetUserVersion(connection);
        requireKnownVersion(unlocked);
        if (unlocked >= migrations.Count)
            return;

        // Cross-process safe: apply one migration per IMMEDIATE (write-locked) transaction, re-reading
        // user_version after the write lock is held. SQLite permits a single writer at a time, and busy_timeout
        // makes a contending opener wait for the lock rather than fail — so the version read under the lock is
        // authoritative: if a concurrent process committed the next migration while we waited, we observe it
        // and skip, never double-applying. An unlocked read would let two processes both see version 0 and both
        // replay every migration: CREATE TABLE then fails with "table already exists" and the head-anchor hook
        // would seed twice.
        while (true)
        {
            using var transaction = connection.BeginTransaction(deferred: false);   // IMMEDIATE: take the write lock now
            var version = GetUserVersion(connection, transaction);                  // authoritative under the write lock
            requireKnownVersion(version);
            if (version >= migrations.Count)
            {
                transaction.Rollback();   // fully migrated — by us across prior iterations, or by a concurrent migrator
                return;
            }

            // One migration per transaction, except that a brand-new database applies all of them under this one lock:
            // the batch's cost is one commit, and a crash before it leaves user_version 0 and no tables, the state the
            // next opener starts from. The version decided here was read under the write lock, so a concurrent opener
            // that lost the race sees the finished schema when it finally gets the lock.
            var through = batchFreshSchema && version == 0 ? migrations.Count : version + 1;
            for (var next = version; next < through; next++)
            {
                ExecuteScript(connection, transaction, migrations[next]);
                SetUserVersion(connection, transaction, next + 1);
                // The completion hook runs after the DDL and the user_version bump but before Commit, so anything it writes
                // lands atomically with this migration, and only in the one process that applied it under the lock (never
                // a racing double seed).
                onMigrationApplied?.Invoke(connection, transaction, next + 1);
            }

            transaction.Commit();
        }
    }

    // The schema cursor, PRAGMA user_version: how many migrations this database has applied. The one reader of it in
    // this assembly; the connection factory reads it at open (the event store's version check and its head-anchor
    // adoption gate) and the re-key reads it as a fact to preserve. The active transaction must be passed when one is
    // pending on the connection: Microsoft.Data.Sqlite refuses to execute a command whose Transaction is unset while a
    // local transaction is open. The unlocked pre-check passes null (no transaction is open there); the under-lock
    // reads pass the live IMMEDIATE transaction.
    internal static int GetUserVersion(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    [SuppressMessage("Security", "CA2100",
        Justification = "user_version is an int controlled by the migrator; PRAGMA does not accept parameters.")]
    private static void SetUserVersion(SqliteConnection connection, SqliteTransaction transaction, int version)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"PRAGMA user_version = {version.ToString(CultureInfo.InvariantCulture)};";
        cmd.ExecuteNonQuery();
    }

    [SuppressMessage("Security", "CA2100",
        Justification = "Migration scripts are trusted, developer-authored DDL, never user input.")]
    private static void ExecuteScript(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
