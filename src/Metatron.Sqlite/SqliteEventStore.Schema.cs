using System.Globalization;
using Metatron.Security;
using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

// The event-log schema: the frozen migration list, and the head anchor (ADR-0025) that migration #8 adds - its
// seed during the migration, its adoption on open, and the helpers that read and re-commit it.
public sealed partial class SqliteEventStore
{
    // Schema migrations applied in order by SqliteMigrator (tracked via PRAGMA user_version). Migration #1
    // is the append-only event-log table: `sequence` is the global monotonic position (`AUTOINCREMENT` ⇒
    // strictly increasing, never reused even after deletes — though the normal log never deletes); `id` is the
    // opaque event id (UNIQUE); the rest is envelope data. The index serves per-stream, in-order reads. A database at
    // user_version N applies exactly the entries after index N-1. Indexes in this list are frozen forever: append only,
    // never reorder.
    private static readonly IReadOnlyList<string> Migrations =
    [
        """
        CREATE TABLE events (
            sequence       INTEGER PRIMARY KEY AUTOINCREMENT,
            id             TEXT    NOT NULL UNIQUE,
            occurred_at    TEXT    NOT NULL,
            stream_id      TEXT    NOT NULL,
            kind           TEXT    NOT NULL,
            payload        TEXT    NOT NULL,
            schema_version INTEGER NOT NULL
        );
        CREATE INDEX ix_events_stream ON events (stream_id, sequence);
        """,

        // Per-row codec marker for transparent payload compression (ADR-0007). 0 = stored verbatim (TEXT),
        // which is exactly what every pre-existing row is — so the DEFAULT 0 keeps old rows readable forever.
        // A non-zero value means `payload` holds that codec's compressed BLOB instead of TEXT.
        "ALTER TABLE events ADD COLUMN payload_codec INTEGER NOT NULL DEFAULT 0;",

        // Snapshot store (ADR-0007): a projection summary keyed by (name, watermark). `state` is an opaque blob
        // Metatron never opens. Rides inside the same encrypted DB file, so it travels with the database.
        """
        CREATE TABLE snapshots (
            name             TEXT    NOT NULL,
            through_sequence INTEGER NOT NULL,
            state            BLOB    NOT NULL,
            created_at       TEXT    NOT NULL,
            PRIMARY KEY (name, through_sequence)
        );
        """,

        // Catch-up checkpoint cursor (ADR-0008): one row per projection name; `position` is the highest
        // sequence the projection has durably folded. A replaceable cursor (upserted), not history — unlike
        // the append-only events table. Rides inside the same encrypted DB file.
        """
        CREATE TABLE checkpoints (
            name     TEXT    NOT NULL PRIMARY KEY,
            position INTEGER NOT NULL
        );
        """,

        // Migration #5 — envelope causality metadata (ADR-0011): three nullable, consumer-owned opaque
        // columns. Nullable with no default means every pre-existing row reads back as null at zero
        // storage cost, and consumers that never stamp them pay ~nothing per row. No index: no port-level
        // read is served by one yet (index-served reads rule — added when a correlation read lands).
        """
        ALTER TABLE events ADD COLUMN correlation_id TEXT NULL;
        ALTER TABLE events ADD COLUMN causation_id   TEXT NULL;
        ALTER TABLE events ADD COLUMN metadata       TEXT NULL;
        """,

        // Migration #6 — the tamper-evident chain (ADR-0017): each row's HMAC/SHA-256 over (previous
        // row's chain hash + this row's canonical encoding — see Metatron.Security.ChainHash). Nullable:
        // rows written before this migration predate the chain (anchored at adoption); every new append
        // writes a hash.
        "ALTER TABLE events ADD COLUMN chain_hash BLOB NULL;",

        // Migration #7 — crypto-shredding key table (ADR-0018): one wrapped (master-key-encrypted) data
        // key per scope (= stream id). Wrapped keys live here, in the same encrypted DB, never in the
        // log (permanent rule). wrapped_key NULL is the shredded tombstone: the key existed and was
        // deliberately destroyed — distinct from "never encrypted", and it blocks new appends to the
        // forgotten scope (fail closed).
        """
        CREATE TABLE stream_keys (
            scope       TEXT NOT NULL PRIMARY KEY,
            wrapped_key BLOB NULL
        );
        """,

        // Migration #8 — the tamper-evident head anchor (ADR-0025): a single committed row recording the
        // log's true head, so dropping the newest rows (tail truncation) is detectable — the backward
        // chain alone cannot see a shorter-but-consistent tail. The CHECK pins it to exactly one row.
        // head_sequence is the highest committed sequence; head_anchor is ChainHash.ComputeHeadAnchor over
        // (head_sequence, that row's chain_hash) under the store's chain mode/key — re-upserted in the same
        // transaction as every append and every sanctioned re-chain, so it can never lag the log.
        """
        CREATE TABLE chain_head (
            id            INTEGER PRIMARY KEY CHECK (id = 1),
            head_sequence INTEGER NOT NULL,
            head_anchor   BLOB    NOT NULL
        );
        """,

        // Migration #9 — wrapped-key format marker (ADR-0069 scope-AAD + ADR-0061 KEK double-wrap). One marker
        // per scope key row selecting the unwrap framing, exactly as payload_codec selects the payload framing.
        // DEFAULT 1 back-fills every pre-existing row to the legacy empty-AAD master-wrap (wrap_codec 1), so
        // current databases keep unwrapping byte-for-byte with no migration of the blobs themselves (the
        // ADR-0036/ADR-0069 back-compat promise). A NULL wrapped_key (the shredded tombstone) ignores the
        // marker — a NULL key short-circuits before unwrap. Migrations are frozen/append-only; this is purely
        // additive and carries NO adoption gate (unlike the migration #8 anchor — AnchorMigrationUserVersion).
        "ALTER TABLE stream_keys ADD COLUMN wrap_codec INTEGER NOT NULL DEFAULT 1;",

        // Migration #10 — covering index for the correlation read port (ADR-0057). Partial (WHERE correlation_id
        // IS NOT NULL) so it indexes only the rows that carry a correlation: the read is `WHERE correlation_id = …
        // ORDER BY sequence`, served as an index range seek with no table scan and no sort step; the common
        // null-correlation rows stay out of the index, keeping it small and the per-append write cost near zero.
        "CREATE INDEX ix_events_correlation ON events (correlation_id, sequence) WHERE correlation_id IS NOT NULL;",

        // Migration #11 — consumer idempotency key (ADR-0066). A nullable, consumer-owned column plus a partial
        // UNIQUE index scoped by stream: a retried append carrying the same (stream_id, idempotency_key) is a
        // defined no-op (returns the existing event), never a duplicate row. Nullable + partial (WHERE … NOT
        // NULL) means every pre-existing row and every keyless append is unconstrained — many NULLs never
        // collide — at near-zero cost. NOT part of the tamper-evident chain (it is a write-path dedup control,
        // not domain content): adding it to the chain frame would break verification of pre-#11 databases, and
        // its integrity guarantee is this UNIQUE index. The key is matched within a stream, so the same key in a
        // different stream is a distinct event.
        """
        ALTER TABLE events ADD COLUMN idempotency_key TEXT NULL;
        CREATE UNIQUE INDEX ux_events_stream_idempotency ON events (stream_id, idempotency_key) WHERE idempotency_key IS NOT NULL;
        """,

        // Migration #12 — snapshot state version (ADR-0064). One marker per snapshot row recording the
        // consumer-declared schema/logic version of the opaque State blob, exactly as payload_codec marks the
        // payload framing. DEFAULT 0 back-fills every pre-existing snapshot to the legacy unversioned policy
        // (state_version 0 = "the consumer never declared a version"); restore behavior is unchanged while a
        // consumer keeps reporting 0, and a version mismatch is refused loudly (forces a full Rebuild). Purely
        // additive, no adoption gate.
        "ALTER TABLE snapshots ADD COLUMN state_version INTEGER NOT NULL DEFAULT 0;",

        // Migration #13 — the bounded re-chain marker (ADR-0086). A bounded payload rewrite commits its re-chain in
        // short transactions, so between them the chain has ONE deliberate break: rows below break_sequence carry
        // their new hashes, while the first row at or above it still chains from old_predecessor_hash.
        // new_predecessor_hash is the hash now stored on the row just below the break, and marker is
        // ChainHash.ComputeRechainMarker over all three under the chain's mode/key, so verification steps across
        // this one break only when the marker is authentic AND matches the stored prefix. The CHECK pins it to at
        // most one row (one break per log). No row = no re-chain in progress, the normal state. Purely additive: no
        // adoption gate, and a database that never runs a bounded rewrite never writes a row.
        """
        CREATE TABLE chain_rechain (
            id                   INTEGER PRIMARY KEY CHECK (id = 1),
            break_sequence       INTEGER NOT NULL,
            old_predecessor_hash BLOB    NOT NULL,
            new_predecessor_hash BLOB    NOT NULL,
            marker               BLOB    NOT NULL
        );
        """,

        // Migration #14: stream floors. A row holds a stream's floor, the sequence of its last event, as
        // RecordStreamFloors writes it; ReadStreamVersion reads it. An ordinary rowid table keyed by the stream id; the
        // CHECK refuses a floor at or below 0. Purely additive, with no backfill: the migration writes no row.
        """
        CREATE TABLE stream_floors (
            stream_id     TEXT    NOT NULL PRIMARY KEY,
            head_sequence INTEGER NOT NULL CHECK (head_sequence > 0)
        );
        """,
    ];

    // Migration #8 (the chain_head head-anchor table, ADR-0025) brings user_version to 8. A database whose
    // user_version was already >= this before an open carried the anchor table across a prior open — so a
    // missing anchor row then is tampering, not a legacy upgrade.
    private const int AnchorMigrationUserVersion = 8;

    // The schema check, the one comparison of a version (PRAGMA user_version, the count of migrations a file has applied)
    // with this release's: the factory hands it the version it reads at open, before the journal-mode pragma and before
    // any key is fetched, and the migrator hands it every version it reads, under its write lock too. A version newer
    // than this release's migrations is refused in both modes, because this release cannot know what a newer one
    // changed. A read-only open (ADR-0101) never migrates, so it reads a log only at exactly this release's version: an
    // older schema lacks tables and columns the reads need. A version of 0 is an empty file or one that was never a
    // Metatron log.
    private void RequireKnownSchemaVersion(int found)
    {
        if (found > Migrations.Count || (_factory.ReadOnly && found != Migrations.Count))
            throw new StoreSchemaVersionException(DataSource, found, Migrations.Count);
        _factory.SchemaVersionCheckedForTests?.Invoke(found);
    }

    // The structural check at open. Migration #1 builds the events table and no later migration drops it, so every
    // Metatron log at a nonzero schema version holds it. A file at a nonzero version without it is another program's
    // database: a misdirected DataSource whose user_version happens to be one this release knows. Without the check, a
    // file at this release's version would open with no migration, and a file at an older version would get the later
    // migrations run over it, its tables added and its user_version moved on. The factory calls it with the version,
    // before the journal-mode pragma and before any migration, so a refused file is left as it was. A file at version 0
    // is empty or new, and migration #1 builds the table. StoreOpenException is the store's refusal of a file that is
    // not a Metatron database, the failure a consumer already catches for a wrong path; the version is a supported one,
    // so StoreSchemaVersionException would misname it.
    private void RequireEventsTable(SqliteConnection connection, int found)
    {
        if (found == 0)
            return;

        using var cmd = connection.CreateCommand();
        // sqlite_schema lists every table; the query returns one row when the events table exists and none otherwise.
        cmd.CommandText = "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = 'events';";
        if (cmd.ExecuteScalar() is not null)
            return;

        throw new StoreOpenException(
            StoreOpenFailure.NotADatabaseOrWrongKey,
            $"Cannot open the Metatron store at '{_factory.DataSourceForMessage}': the database has no events table, so it holds no Metatron "
            + $"log, though its schema version, {found.ToString(CultureInfo.InvariantCulture)}, is one this release knows. "
            + "Check the path: it may name another program's database. The open changed nothing.",
            innerException: null);
    }

    // The ordered schema migration scripts, exposed to tests so a regression can
    // reconstruct a faithful pre-anchor (pre-migration-#8) database from the REAL migration prefix — never a
    // hand-copied duplicate that could drift from the frozen list. Read-only: the list itself is immutable.
    internal static IReadOnlyList<string> MigrationScripts => Migrations;

    // The user_version reached by migration #8 (the head-anchor table); exposed to tests so a regression can
    // assert the pre-anchor boundary without re-encoding the constant.
    internal static int HeadAnchorMigrationVersion => AnchorMigrationUserVersion;

    // Head-anchor adoption (ADR-0025): the one place the whole rule is told. A non-empty log that predates migration #8
    // gets its first anchor row from its current head only when the store that opens it has no chain key
    // (SeedLegacyHeadAnchor). A keyed store signs every row it writes, and an anchor seeded at open would vouch for rows
    // it never checked: a log whose newest rows and anchor table were dropped, and whose user_version was rewound below
    // #8, would get a fresh anchor over the cut head. So a keyed legacy log stays unanchored, VerifyHead reports
    // NoAnchor, and its writes are refused until Maintenance.RechainLog anchors it as it stands. An unkeyed anchor
    // protects nothing a writer cannot recompute, so an unkeyed legacy log keeps its seed. SqliteMigrator runs this hook
    // inside migration #8's own transaction, after the chain_head `CREATE TABLE` and before the commit, so the table and
    // its seed row are crash-atomic: a power loss can never leave the table without its row, a state in which an intact
    // pre-anchor log would reopen as falsely tampered (NoAnchor). The hook fires only for a migration #8 that actually
    // ran on this open, never for one a re-run skips. An anchor row deleted outside the store sits on a log already past
    // #8, so nothing seeds it again: re-seeding would re-bless whatever head now exists and launder a tail truncation,
    // so the row stays missing and whole-log VerifyIntegrity fails closed. That is why the constructor keeps the schema
    // version it found at open, and why its fallback, AdoptHeadAnchorIfMissing, seeds only when migration #8 ran on this
    // open. An empty log seeds nothing: its first append writes the anchor. The head is read in this same transaction
    // (the events table is committed and visible), and the anchor is computed from the head row's own stored chain hash.
    private void SeedHeadAnchorForMigration(SqliteConnection connection, SqliteTransaction transaction, int appliedVersion)
    {
        if (appliedVersion != AnchorMigrationUserVersion)
            return; // only migration #8 seeds the head anchor; every other migration is a pure no-op here

        var head = ReadActualHead(connection, transaction);
        if (head is not { } actual)
            return; // empty log — nothing to anchor; the first append seeds it

        // Test-only crash injection (SqliteDatabaseOptions.HeadAnchorSeedCrashForTests, carried on the factory because
        // the migration runs in the constructor): a throw here, after the table is created and before its row is
        // written, rolls back the whole migration. Null in production: one null check on the one-time adoption path,
        // never the append hot path.
        _factory.HeadAnchorSeedCrashForTests?.Invoke();

        SeedLegacyHeadAnchor(connection, transaction, actual);
    }

    // The constructor's fallback adoption for a non-empty log with no anchor row (the rule is at
    // SeedHeadAnchorForMigration). It seeds only when migration #8 ran on this open; on an already-migrated log a
    // missing row was deleted outside the store (or left by a database seeded by an older release), and it stays
    // missing so verification fails closed. On that upgrade open, the reads and the seed run in one IMMEDIATE
    // transaction, so another writer cannot move the head between them; every other open reads nothing here.
    private void AdoptHeadAnchorIfMissing(bool anchorMigrationJustApplied)
    {
        if (!anchorMigrationJustApplied)
            return; // an anchor missing on an already-migrated log is NOT re-blessed; verify fails closed instead

        using var transaction = _writeConnection.BeginTransaction(deferred: false);
        var head = ReadActualHead(_writeConnection, transaction);
        if (head is not { } actual)
            return; // empty log: no head to anchor yet

        if (HasHeadAnchorRow(_writeConnection, transaction))
            return; // already anchored

        SeedLegacyHeadAnchor(_writeConnection, transaction, actual);
        transaction.Commit();
    }

    // The two adoption roads' only write: the anchor over `head`, and none when this store holds a chain key (the rule is
    // at SeedHeadAnchorForMigration).
    private void SeedLegacyHeadAnchor(SqliteConnection connection, SqliteTransaction transaction, (long Sequence, byte[] ChainHash) head)
    {
        if (_chainKey is not null)
            return;

        UpsertChainHead(connection, transaction, head.Sequence, head.ChainHash);
    }

    // Whether the head-anchor row exists. A damaged row (a NULL the store never writes) counts as present: re-seeding it
    // here would bless whatever was done to the log, and VerifyIntegrity and VerifyHead report the damage instead.
    private static bool HasHeadAnchorRow(SqliteConnection connection, SqliteTransaction transaction)
    {
        try
        {
            return ReadHeadAnchorRow(connection, transaction) is not null;
        }
        catch (InvalidDataException)
        {
            return true;
        }
    }

    // Recompute + UPSERT the single chain_head row to commit the new true head (ADR-0025). Must be called
    // inside the same critical section (write gate) and the same transaction as the row insert / re-chain
    // that produced (headSequence, headChainHash), so the committed anchor can never lag the log. A
    // headSequence of 0 with the genesis hash records an empty log (e.g. a full truncation) — verification
    // treats that as "head is sequence 0", consistent with an empty events table.
    private void UpsertChainHead(SqliteConnection connection, SqliteTransaction? transaction, long headSequence, byte[] headChainHash)
    {
        var anchor = ChainHash.ComputeHeadAnchor(_chainKey, headSequence, headChainHash);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            """
            INSERT INTO chain_head (id, head_sequence, head_anchor)
            VALUES (1, $seq, $anchor)
            ON CONFLICT (id) DO UPDATE SET head_sequence = $seq, head_anchor = $anchor;
            """;
        cmd.Parameters.AddWithValue("$seq", headSequence);
        cmd.Parameters.AddWithValue("$anchor", anchor);
        cmd.ExecuteNonQuery();
    }

    // The log's actual head (highest sequence + that row's chain_hash), or null when the log is empty. The
    // chain_hash can itself be null for a pre-ADR-0017 head row (anchored at adoption) — surfaced as genesis
    // so the anchor still has a defined 32-byte input.
    private static (long Sequence, byte[] ChainHash)? ReadActualHead(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT sequence, chain_hash FROM events ORDER BY sequence DESC LIMIT 1;";
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        var hash = reader.IsDBNull(1) ? ChainHash.Genesis : reader.GetFieldValue<byte[]>(1);
        return (reader.GetInt64(0), hash);
    }

    // The committed head-anchor row (head_sequence, head_anchor), or null when migration #8's table holds
    // no row — the legacy/pre-adoption case verification deliberately skips.
    private static (long Sequence, byte[] Anchor)? ReadHeadAnchorRow(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT head_sequence, head_anchor FROM chain_head WHERE id = 1;";
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        // Both columns are NOT NULL in the schema, so a NULL means the table was rebuilt outside the store. It is
        // reported as damage rather than surfacing as the reader's "data is NULL" error.
        if (reader.IsDBNull(0) || reader.IsDBNull(1))
            throw new InvalidDataException(
                "The head-anchor row (ADR-0025) holds a NULL value the store never writes: it was altered outside the store.");
        return (reader.GetInt64(0), reader.GetFieldValue<byte[]>(1));
    }
}
