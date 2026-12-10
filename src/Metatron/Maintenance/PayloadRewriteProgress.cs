namespace Metatron.Maintenance;

/// <summary>
/// How far a batched payload rewrite (<see cref="ICompactionMaintenance.RewritePayloads"/>, Metatron ADR-0086) has
/// durably progressed. Reported after every committed transaction and returned when the call completes. Every figure
/// counts committed work only, and every commit leaves a log that verifies.
/// </summary>
/// <param name="RewrittenCount">Payloads rewritten and committed by this call so far.</param>
/// <param name="CommittedTransactions">Transactions committed by this call so far.</param>
/// <param name="LastRewrittenSequence">The highest sequence whose rewrite has committed, or 0 when none has. A call
/// stopped by a crash, a cancellation, or a failure resumes by passing the rewrites above this sequence.</param>
/// <param name="RechainedThroughSequence">The highest sequence whose chain hash is committed in its final form.</param>
/// <param name="IsChainComplete"><see langword="true"/> once the re-chain has reached the head, so no re-chain is
/// left in progress; <see langword="false"/> while the walk is still below the head.</param>
public sealed record PayloadRewriteProgress(
    long RewrittenCount,
    long CommittedTransactions,
    long LastRewrittenSequence,
    long RechainedThroughSequence,
    bool IsChainComplete);
