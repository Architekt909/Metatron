using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Metatron.Maintenance;

namespace Metatron.Sqlite;

/// <summary>
/// Thrown by a chain write (an append, a payload rewrite or a truncation that removes events) when the newest links
/// of the committed log do not recompute under this store's chain configuration, or when the head anchor (ADR-0025)
/// does not name the newest event or is missing from a non-empty log, as after the newest events or the anchor were
/// deleted outside the store. A payload rewrite or a truncation also throws it when a stored link it would sign again
/// does not verify, and the message names that row. The transaction that threw rolls back.
/// <see cref="ICompactionMaintenance.RechainLog"/> is not refused.
/// </summary>
[SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
    Justification = "Deliberate: this exception always carries the store path and the newest sequence, the two facts a "
        + "consumer needs to act on it.")]
public sealed class StoreChainMismatchException : InvalidOperationException
{
    internal StoreChainMismatchException(string storePath, long newestSequence, string? committedSummary)
        : base(BuildMessage(FileNamedDataSource.ForMessage(storePath), newestSequence, committedSummary))
    {
        StorePath = FileNamedDataSource.ForMessage(storePath);
        NewestSequence = newestSequence;
    }

    // The head-anchor refusal: `headAnchorFault` is the sentence VerifyHead gives for the same anchor.
    internal StoreChainMismatchException(string storePath, long newestSequence, string headAnchorFault, string? committedSummary)
        : base(BuildHeadAnchorMessage(FileNamedDataSource.ForMessage(storePath), headAnchorFault, committedSummary))
    {
        StorePath = FileNamedDataSource.ForMessage(storePath);
        NewestSequence = newestSequence;
    }

    // The link refusal: the stored link at `divergentSequence` does not verify, and `walkFailure` is the integrity walk's
    // sentence for it.
    internal StoreChainMismatchException(
        string storePath, long newestSequence, long divergentSequence, string walkFailure, string? committedSummary)
        : base(BuildLinkMessage(FileNamedDataSource.ForMessage(storePath), divergentSequence, walkFailure, committedSummary))
    {
        StorePath = FileNamedDataSource.ForMessage(storePath);
        NewestSequence = newestSequence;
    }

    /// <summary>The path of the store that refused the write, as the message shows it: a SQLite <c>file:</c> URI up to its query or fragment, then <c>?...</c>.</summary>
    public string StorePath { get; }

    /// <summary>
    /// The sequence of the newest event the log holds, 0 when it holds none. A refusal of a stored link names the row
    /// whose link did not verify in its message.
    /// </summary>
    public long NewestSequence { get; }

    // The safe reading leads (changed outside the store), then the check with the writer's configuration; RechainLog is
    // named last and only for a deliberate change, because a forger without the key can make a changed log look like a
    // key that does not fit.
    // With a `committedSummary`, the message speaks for the refused transaction alone and then says what the call had
    // already committed.
    private static string BuildMessage(string storePath, long newestSequence, string? committedSummary) =>
        $"The newest event (sequence {newestSequence.ToString(CultureInfo.InvariantCulture)}) of the Metatron store at " +
        $"'{storePath}' does not verify under this store's chain configuration: the log was changed outside the store, " +
        "or it was written under a different chain key or mode. " +
        NothingWritten(committedSummary) +
        $"Check the log with {nameof(SqliteEventStore.VerifyIntegrity)} on a store opened with the chain configuration " +
        "that wrote it. Only for a deliberate change of chain key or mode, convert the log with " +
        $"Maintenance.{nameof(ICompactionMaintenance.RechainLog)}.";

    // The anchor's own sentence leads (it names the recorded and the found head, or both causes of a missing anchor),
    // then the safe steps: copy the file aside, check it, and, when events may be missing, compare it with a backup
    // restored to a new path, never over this file, because a backup older than this log's head lacks events this file
    // still holds. A log that predates the anchor lost nothing, so the comparison is conditional. RechainLog is named
    // last and only to accept the log as it stands, because it re-anchors on whatever head remains.
    private static string BuildHeadAnchorMessage(string storePath, string headAnchorFault, string? committedSummary) =>
        $"The head anchor of the Metatron store at '{storePath}' does not match the log. {headAnchorFault} " +
        NothingWritten(committedSummary) +
        $"Copy the file aside first, and check it with {nameof(SqliteEventStore.VerifyIntegrity)}. If events may be " +
        "missing, restore your newest backup to a new path, never over this file, and compare the two: a backup " +
        "older than this log's head lacks events this file still holds. Only to accept the log as it now stands and " +
        "keep writing to it, re-anchor it with " +
        $"Maintenance.{nameof(ICompactionMaintenance.RechainLog)}.";

    // The walk's sentence names the row; RechainLog is named only to accept the log as it stands, after the check.
    private static string BuildLinkMessage(string storePath, long divergentSequence, string walkFailure, string? committedSummary) =>
        $"The stored chain of the Metatron store at '{storePath}' does not verify at sequence " +
        $"{divergentSequence.ToString(CultureInfo.InvariantCulture)}: {walkFailure} " +
        NothingWritten(committedSummary) +
        $"Check the log with {nameof(SqliteEventStore.VerifyIntegrity)}. To erase or rewrite anyway, accept the log as " +
        $"it stands with Maintenance.{nameof(ICompactionMaintenance.RechainLog)}, then retry.";

    private static string NothingWritten(string? committedSummary) =>
        committedSummary is null
            ? "No event was written or changed. "
            : $"No event was written or changed by this transaction. {committedSummary} ";
}
