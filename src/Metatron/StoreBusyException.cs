using System.Diagnostics.CodeAnalysis;

namespace Metatron;

/// <summary>
/// Thrown when another connection stands in a store operation's way past the configured busy-timeout budget
/// (Metatron ADR-0062): it held a lock on the database (often the write lock, held by a writer in another process), or
/// it was reading or checkpointing the write-ahead log that a truncating checkpoint must reset. The operation gave up
/// rather than block forever. This is a terminal but retryable contention failure: reload
/// nothing, retry once the other connection is done (or raise the busy-timeout budget if prolonged contention is
/// expected). A dedicated type so a consumer can tell legitimate "someone else holds it, retry" contention apart from
/// a corrupt database (which surfaces as an unrelated driver error, never this type) and from a stale-version conflict
/// (<see cref="ConcurrencyException"/>): catching the broader <see cref="TimeoutException"/> alone could not make that
/// distinction.
/// Derives from <see cref="TimeoutException"/> — the budget elapsing is a timeout, so an existing <c>catch</c>
/// of the base type still catches it.
/// </summary>
[SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
    Justification = "Deliberate: the adapter raises this with a single composed, actionable message wrapping the "
        + "SQLite error that reported the contention; the (message, inner) shape is the only one used and it is never serialized "
        + "(mirrors IncompleteRestoreException / TruncatedHistoryException).")]
public sealed class StoreBusyException : TimeoutException
{
    /// <summary>Creates the contention failure with an actionable message, wrapping the SQLite error that reported the contention.</summary>
    public StoreBusyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
