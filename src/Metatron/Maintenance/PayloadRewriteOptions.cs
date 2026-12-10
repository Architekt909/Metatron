namespace Metatron.Maintenance;

/// <summary>
/// The write-lock budget for a batched payload rewrite (<see cref="ICompactionMaintenance.RewritePayloads"/>, Metatron
/// ADR-0086). The rewrite walks the log upward from its lowest rewritten sequence in short transactions, and each
/// transaction ends at the first internal page boundary where either limit is reached. Between transactions the write
/// lock is free, so concurrent appenders proceed. Neither limit changes the result — only how the work is sliced.
/// </summary>
public sealed class PayloadRewriteOptions
{
    /// <summary>
    /// The most rows one transaction re-chains (each row: one hash and one UPDATE, plus the re-encode when the row is
    /// rewritten). At least 1. Default 10,000.
    /// </summary>
    public int MaxRowsPerTransaction { get; init; } = 10_000;

    /// <summary>
    /// The target write-lock hold per transaction, including its commit, measured on a monotonic timer from the moment
    /// the lock is acquired. The commit's cost grows with the work done, so the walk keeps a running (pessimistic)
    /// estimate of commit time and stops working early enough for work plus commit to fit; the work phase ends at an
    /// internal page boundary (128 rows). It is a target, not a hard cap: storage sync latency can push a commit past
    /// it. <see cref="TimeSpan.Zero"/> commits after every page; <see cref="System.Threading.Timeout.InfiniteTimeSpan"/>
    /// disables the time limit (rows only). Default 200 ms.
    /// </summary>
    public TimeSpan MaxTransactionDuration { get; init; } = TimeSpan.FromMilliseconds(200);
}
