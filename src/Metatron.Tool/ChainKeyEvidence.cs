using System.Security.Cryptography;
using Metatron.Security;
using Metatron.Sqlite;
using Microsoft.Data.Sqlite;

namespace Metatron.Tool;

/// <summary>What the stored chain shows about the key it was written under, relative to the key the verifier was given (or none).</summary>
internal enum ChainKeyFit
{
    /// <summary>A link or the head anchor recomputes under the given key (or, with none given, without a key): the key is the writer's.</summary>
    Fits,

    /// <summary>No key was given, and nothing recomputes without one: the chain appears keyed, and only the writer's key can check it.</summary>
    KeyNeeded,

    /// <summary>
    /// A key was given, and nothing recomputes under it: the log was changed, or the key is not the writer's. A forger
    /// without the key produces exactly this, so it is a failed check, never a question about the key.
    /// </summary>
    KeyUnproved,
}

/// <summary>
/// Weighs a chain that does not verify under the given key. A link (a row's stored chain hash, recomputed from its
/// predecessor's stored hash and its own frame) or the head anchor that recomputes under a key proves the writer used
/// that key, because a chance match of a 32-byte digest has a probability of 2^-256. So anything else that recomputes
/// shows the mismatch is damage.
/// <para>When nothing recomputes, the two cases differ. With no key given, the chain appears keyed and cannot be
/// checked at all: the verifier asks for the key, and the check with it gives the verdict. With a key given, the
/// evidence cannot tell a wrong key from a forgery: <see cref="ChainHash"/> is public, so anyone with write access and
/// no key can recompute every link and the anchor unkeyed, or garble them, and either looks like "the key does not
/// fit". Only the writer's key can settle it, and a key holder's check must never be talked out of its key, so that
/// case is a failed check.</para>
/// <para>The one input this misreads is, without a key, an unkeyed chain damaged in every link weighed and in its
/// anchor, which reads as keyed: nothing an accident produces, and anyone able to rewrite every row of an unkeyed
/// chain can as easily recompute it, which an unkeyed chain cannot detect in any case.</para>
/// </summary>
internal static class ChainKeyEvidence
{
    /// <summary>
    /// The links the head-only check weighs: the head row's own link and its predecessor's. One damaged row breaks at
    /// most two links, its own and its successor's, so damage confined to the head row leaves its predecessor's link
    /// whole, and a changed anchor leaves both.
    /// </summary>
    public const int HeadCheckLinks = SqliteEventStore.ConfigurationEvidenceLinks;

    /// <summary>
    /// Weighs the head anchor and the links, every link of the log, or only the newest <paramref name="newestLinks"/>
    /// for the O(1) head check. Called only after a check under <paramref name="chainKey"/> found a key-dependent
    /// mismatch, so it stops at the first thing that recomputes under that key. It reads in the caller's
    /// <paramref name="snapshot"/>, the one the check it weighs read.
    /// </summary>
    public static ChainKeyFit Assess(SqliteConnection connection, SqliteTransaction snapshot, byte[]? chainKey, int? newestLinks = null)
    {
        if (IntegrityVerifier.AnchorRecomputes(connection, snapshot, chainKey) || AnyLinkRecomputes(connection, snapshot, chainKey, newestLinks))
            return ChainKeyFit.Fits;
        return chainKey is null ? ChainKeyFit.KeyNeeded : ChainKeyFit.KeyUnproved;
    }

    /// <summary>What the evidence means and what to do; for any result but <see cref="ChainKeyFit.Fits"/>.</summary>
    public static string Explain(ChainKeyFit fit) => fit switch
    {
        ChainKeyFit.KeyNeeded =>
            "the hash chain appears keyed (HMAC-SHA256), and no chain key was given: no link checked recomputes without "
            + "a key, nor does the head anchor where there is one. Pass the writer's chain key with --chain-key-env VAR "
            + "(an unkeyed chain damaged in every link checked would look the same; the key tells them apart)",

        // The safe reading leads, and nothing here suggests another key or none: a forger without the key can make a
        // changed log look like a key that does not fit, and a check without the key would pass the forgery.
        ChainKeyFit.KeyUnproved =>
            "nothing checked recomputes under the key from --chain-key-env, so the log was changed, or this is not the "
            + "key the writer used. A check with the writer's key that fails means the log was changed",
        _ => throw new ArgumentOutOfRangeException(nameof(fit), fit, "a chain the key fits needs no explanation"),
    };

    private static bool AnyLinkRecomputes(SqliteConnection connection, SqliteTransaction snapshot, byte[]? chainKey, int? newestLinks)
    {
        // The caller's one read snapshot, so a concurrent append cannot hand the walk a predecessor from another state of
        // the log.
        using var cmd = connection.CreateCommand();
        cmd.Transaction = snapshot;
        if (newestLinks is { } count)
        {
            // The newest count + 1 rows via the primary-key index, re-sorted oldest first: the extra row is the
            // predecessor of the oldest link weighed.
            cmd.CommandText = "SELECT * FROM (SELECT * FROM events ORDER BY sequence DESC LIMIT $rows) ORDER BY sequence ASC;";
            cmd.Parameters.AddWithValue("$rows", count + 1);
        }
        else
        {
            // Every row in chain order; SELECT * with name-based mapping tolerates old schemas.
            cmd.CommandText = "SELECT * FROM events ORDER BY sequence ASC;";
        }

        using var reader = cmd.ExecuteReader();
        var columns = EventReader.ColumnMap(reader);
        if (!columns.TryGetValue("chain_hash", out var hashOrdinal))
            return false;

        var rows = StoredLinks(reader, columns, hashOrdinal);
        if (newestLinks is not { } linkCount)
            return AnyRecomputes(rows, ChainHash.Genesis, chainKey);

        // A window holding no more rows than links is the whole log, whose first chained row links to genesis; a longer
        // one starts mid-log, and its oldest row only lends its hash to the next.
        var window = rows.ToList();
        return AnyRecomputes(window, window.Count <= linkCount ? ChainHash.Genesis : null, chainKey);
    }

    // Each row as its stored chain hash (null for a pre-chain row) and its frame (null for a row with a value the store
    // never writes: it cannot be framed, so its link is no evidence either way).
    private static IEnumerable<(byte[]? Hash, ChainFrame? Frame)> StoredLinks(SqliteDataReader reader, Dictionary<string, int> columns, int hashOrdinal)
    {
        while (reader.Read())
        {
            if (reader.IsDBNull(hashOrdinal))
            {
                yield return (null, null);
                continue;
            }

            ChainFrame? frame;
            try
            {
                frame = IntegrityVerifier.FrameFromRow(reader, columns, EventReader.Sequence(reader, columns));
            }
            catch (InvalidDataException)
            {
                frame = null;
            }

            yield return (reader.GetFieldValue<byte[]>(hashOrdinal), frame);
        }
    }

    // Whether any link recomputes under the key (unkeyed when it is null). A link needs a predecessor hash and a stored
    // hash of one digest each; a pre-chain row has no link and passes the predecessor on to the next chained row, as
    // the writer's walk does.
    private static bool AnyRecomputes(IEnumerable<(byte[]? Hash, ChainFrame? Frame)> rows, byte[]? previous, byte[]? chainKey)
    {
        foreach (var (hash, frame) in rows)
        {
            if (hash is null)
                continue;

            if (previous is { Length: ChainHash.Length } && hash.Length == ChainHash.Length && frame is not null
                && CryptographicOperations.FixedTimeEquals(ChainHash.Compute(chainKey, previous, frame), hash))
            {
                return true;
            }

            previous = hash;
        }

        return false;
    }
}
