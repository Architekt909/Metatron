using Metatron.Snapshots;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

/// <summary>
/// The SQLite-backed <see cref="ISnapshotStore"/> (Metatron ADR-0007). Snapshots live in the <c>snapshots</c>
/// table inside the same encrypted database file as the log (created by <see cref="SqliteEventStore"/>'s
/// migrations), so they are encrypted at rest and travel with the database. The <see cref="Snapshot.State"/>
/// blob is opaque — stored and returned verbatim, never inspected. Thread-safe (ADR-0012): writes serialize
/// through the owning store's writer gate; reads run on per-operation read connections.
/// </summary>
public sealed class SqliteSnapshotStore : ISnapshotStore
{
    // The snapshot column list every full read selects, in the order ReadSnapshot reads by ordinal. Defined once and
    // spliced into each query as a compile-time constant, so no copy can drift and silently misread a column.
    private const string SnapshotColumns = "name, through_sequence, state, created_at, state_version";

    private readonly SqliteEventStore _store;

    /// <summary>Creates a snapshot store over <paramref name="store"/>'s database and connections.</summary>
    public SqliteSnapshotStore(SqliteEventStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <inheritdoc/>
    public void Save(Snapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        _store.ExecuteProjectionWrite(connection =>
        {
            using var cmd = connection.CreateCommand();
            // Upsert: re-taking a snapshot at the same (name, watermark) replaces the prior blob. Snapshots are a
            // derived, replaceable acceleration — overwrite is safe here, unlike the append-only events table.
            cmd.CommandText =
                """
                INSERT INTO snapshots (name, through_sequence, state, created_at, state_version)
                VALUES ($name, $seq, $state, $created, $state_version)
                ON CONFLICT (name, through_sequence)
                    DO UPDATE SET state = excluded.state, created_at = excluded.created_at, state_version = excluded.state_version;
                """;
            cmd.Parameters.AddWithValue("$name", snapshot.ProjectionName);
            cmd.Parameters.AddWithValue("$seq", snapshot.ThroughSequence);
            cmd.Parameters.AddWithValue("$state", snapshot.State);
            cmd.Parameters.AddWithValue("$created", SqliteEventStore.FormatStoredInstant(snapshot.CreatedAt));
            // The consumer-declared state version (ADR-0064); 0 = unversioned (the default), so pre-versioning
            // saves and consumers that never override it keep storing 0 and restoring unchanged.
            cmd.Parameters.AddWithValue("$state_version", snapshot.StateVersion);
            return cmd.ExecuteNonQuery();
        });
    }

    /// <inheritdoc/>
    public Snapshot? TryLoadLatest(string projectionName)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);

        return _store.ExecuteRead(connection =>
        {
            using var cmd = connection.CreateCommand();
            // Highest watermark first; LIMIT 1 walks the (name, through_sequence) primary-key index backwards.
            cmd.CommandText =
                $"""
                SELECT {SnapshotColumns}
                FROM snapshots
                WHERE name = $name
                ORDER BY through_sequence DESC
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$name", projectionName);
            return ReadOne(cmd);
        });
    }

    /// <inheritdoc/>
    public Snapshot? TryLoadLatestBefore(string projectionName, long throughSequence)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);

        return _store.ExecuteRead(connection =>
        {
            using var cmd = connection.CreateCommand();
            // The newest snapshot that does NOT overshoot the target watermark. `through_sequence <= $seq`
            // then `ORDER BY through_sequence DESC LIMIT 1` walks the (name, through_sequence) primary-key
            // index backwards from $seq and stops at the first hit — an index range seek that reads exactly
            // one row, so only the one needed blob is deserialized, never the whole set.
            cmd.CommandText =
                $"""
                SELECT {SnapshotColumns}
                FROM snapshots
                WHERE name = $name AND through_sequence <= $seq
                ORDER BY through_sequence DESC
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$name", projectionName);
            cmd.Parameters.AddWithValue("$seq", throughSequence);
            return ReadOne(cmd);
        });
    }

    /// <inheritdoc/>
    public Snapshot? TryLoad(string projectionName, long throughSequence)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);

        return _store.ExecuteRead(connection =>
        {
            using var cmd = connection.CreateCommand();
            // The one snapshot at the exact watermark, if any: an equality lookup on the (name, through_sequence)
            // primary key.
            cmd.CommandText =
                $"""
                SELECT {SnapshotColumns}
                FROM snapshots
                WHERE name = $name AND through_sequence = $seq;
                """;
            cmd.Parameters.AddWithValue("$name", projectionName);
            cmd.Parameters.AddWithValue("$seq", throughSequence);
            return ReadOne(cmd);
        });
    }

    /// <inheritdoc/>
    public IReadOnlyList<Snapshot> List(string projectionName)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);

        return _store.ExecuteRead(connection =>
        {
            using var cmd = connection.CreateCommand();
            // Every snapshot for this projection, oldest to newest: a forward scan of the (name,
            // through_sequence) primary-key index for this name.
            cmd.CommandText =
                $"""
                SELECT {SnapshotColumns}
                FROM snapshots
                WHERE name = $name
                ORDER BY through_sequence ASC;
                """;
            cmd.Parameters.AddWithValue("$name", projectionName);

            var snapshots = new List<Snapshot>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                snapshots.Add(ReadSnapshot(reader));
            return (IReadOnlyList<Snapshot>)snapshots;
        });
    }

    /// <inheritdoc/>
    public IReadOnlyList<SnapshotInfo> ListInfo(string projectionName)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);

        return _store.ExecuteRead(connection =>
        {
            using var cmd = connection.CreateCommand();
            // Metadata only: the blob column `state` is never selected. length(state) returns the blob's byte count
            // from the row's record header, which SQLite stores ahead of the value, so the blob's bytes (usually in
            // overflow pages for anything past a page) are not read. Same rows and order as List: the
            // (name, through_sequence) primary-key index, ascending.
            cmd.CommandText =
                """
                SELECT through_sequence, created_at, state_version, length(state)
                FROM snapshots
                WHERE name = $name
                ORDER BY through_sequence ASC;
                """;
            cmd.Parameters.AddWithValue("$name", projectionName);

            var infos = new List<SnapshotInfo>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                infos.Add(new SnapshotInfo
                {
                    ProjectionName = projectionName,
                    ThroughSequence = reader.GetInt64(0),
                    CreatedAt = SqliteEventStore.ParseStoredInstant(reader.GetString(1)),
                    StateVersion = reader.GetInt32(2),
                    StateLength = reader.GetInt64(3),
                });
            }

            return (IReadOnlyList<SnapshotInfo>)infos;
        });
    }

    /// <inheritdoc/>
    public void Delete(string projectionName, long throughSequence)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);

        _store.ExecuteWrite(connection =>
        {
            using var cmd = connection.CreateCommand();
            // Removes the one snapshot at this exact watermark: an equality delete on the (name,
            // through_sequence) primary key; a no-op if it was already gone.
            cmd.CommandText = "DELETE FROM snapshots WHERE name = $name AND through_sequence = $seq;";
            cmd.Parameters.AddWithValue("$name", projectionName);
            cmd.Parameters.AddWithValue("$seq", throughSequence);
            return cmd.ExecuteNonQuery();
        });
    }

    private static Snapshot? ReadOne(SqliteCommand cmd)
    {
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadSnapshot(reader) : null;
    }

    private static Snapshot ReadSnapshot(SqliteDataReader reader) => new()
    {
        ProjectionName = reader.GetString(0),
        ThroughSequence = reader.GetInt64(1),
        State = reader.GetFieldValue<byte[]>(2),
        CreatedAt = SqliteEventStore.ParseStoredInstant(reader.GetString(3)),
        StateVersion = reader.GetInt32(4),
    };
}
