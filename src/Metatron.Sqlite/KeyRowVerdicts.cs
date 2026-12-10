using Microsoft.Data.Sqlite;

namespace Metatron.Sqlite;

/// <summary>
/// What one write transaction read from the key table: for each scope whose key row it read, whether that row said the
/// scope is shredded. The store's write path asks it before it uses a cached data key, so the key row, not the cache,
/// decides every write.
/// </summary>
/// <remarks>
/// <para><b>One transaction.</b> <see cref="TryGet"/> and <see cref="Record"/> compare the transaction they are given
/// with the one they remember, by reference; a different transaction empties the set first. A verdict therefore never
/// outlives the transaction that read it, and no caller has to clear anything when its transaction commits or rolls
/// back. Within the transaction a verdict stays true: the write transaction holds SQLite's write lock from
/// <c>BEGIN IMMEDIATE</c>, so no writer, in this process or another, changes a key row while it runs.</para>
/// <para><b>Not internally synchronized.</b> Every call is made under the owning store's key gate, like
/// <see cref="DataKeyCache"/>. It holds no key bytes, so there is nothing to zero.</para>
/// </remarks>
internal sealed class KeyRowVerdicts
{
    // The largest capacity the set keeps from one transaction to the next (see Adopt). One append records one scope,
    // or two with a label, so an ordinary transaction stays far below it.
    private const int RetainedCapacity = 16;

    // Scope → true when its key row is a tombstone (or, for a labelled pair, when its stream's is).
    private Dictionary<PayloadKeyScope, bool> _shredded = [];

    // The transaction the verdicts belong to. A disposed transaction stays referenced until the next write fetch; it
    // holds no key bytes.
    private SqliteTransaction? _transaction;

    /// <summary>
    /// Returns <see langword="true"/> and the recorded verdict when <paramref name="scope"/> was recorded in
    /// <paramref name="transaction"/>. A transaction other than the remembered one empties the set and is remembered in
    /// its place, and the result is <see langword="false"/>.
    /// </summary>
    internal bool TryGet(SqliteTransaction transaction, PayloadKeyScope scope, out bool shredded)
    {
        Adopt(transaction);

        return _shredded.TryGetValue(scope, out shredded);
    }

    /// <summary>
    /// Records what <paramref name="transaction"/> read for <paramref name="scope"/>. A transaction other than the
    /// remembered one empties the set first and is remembered in its place.
    /// </summary>
    internal void Record(SqliteTransaction transaction, PayloadKeyScope scope, bool shredded)
    {
        Adopt(transaction);

        _shredded[scope] = shredded;
    }

    // Makes the set belong to the given transaction: a transaction other than the remembered one empties the set first.
    // Dictionary.Clear keeps the backing arrays and wipes the whole bucket array whenever the set held entries, so after
    // one batch over many scopes a kept set would hold that batch's memory for the store's lifetime and make every later
    // transaction pay a clear sized to it. Above RetainedCapacity the set is therefore replaced by a new, empty one,
    // whose arrays are allocated at its first Record; at or below it the arrays are reused, so an ordinary append
    // allocates nothing here. The replacement costs one allocation after a transaction that already read that many rows.
    private void Adopt(SqliteTransaction transaction)
    {
        if (ReferenceEquals(transaction, _transaction))
        {
            return;
        }

        if (_shredded.Capacity > RetainedCapacity)
        {
            _shredded = [];
        }
        else
        {
            _shredded.Clear();
        }

        _transaction = transaction;
    }
}
