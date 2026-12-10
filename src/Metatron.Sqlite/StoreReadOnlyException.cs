using System.Diagnostics.CodeAnalysis;

namespace Metatron.Sqlite;

/// <summary>
/// Thrown when something tries to write through a store opened with <see cref="SqliteDatabaseOptions.ReadOnly"/>
/// (Metatron ADR-0101): an append, a maintenance operation, a snapshot or checkpoint write, a transactional projection
/// run, or an offline re-key or restore given read-only options. Thrown before anything is changed. Derives from
/// <see cref="InvalidOperationException"/>, the type of the store's other refusals.
/// </summary>
[SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
    Justification = "Deliberate: this exception must always carry the store path, the fact a consumer needs to act on it "
        + "(mirrors StoreKeyMissingException and StoreOpenException).")]
public sealed class StoreReadOnlyException : InvalidOperationException
{
    /// <summary>Creates the refusal for the store at <paramref name="storePath"/>.</summary>
    public StoreReadOnlyException(string storePath)
        : base(
            $"The Metatron store at '{FileNamedDataSource.ForMessage(storePath)}' was opened read-only (SqliteDatabaseOptions.ReadOnly), so it refuses every " +
            "write: appends, maintenance, snapshot and checkpoint writes, re-key and restore. Nothing was changed. Writes " +
            "belong to the process that owns this log; open it there without ReadOnly.")
    {
        StorePath = FileNamedDataSource.ForMessage(storePath);
    }

    /// <summary>The path of the store that refused the write, as the message shows it: a SQLite <c>file:</c> URI up to its query or fragment, then <c>?...</c>.</summary>
    public string StorePath { get; }
}
