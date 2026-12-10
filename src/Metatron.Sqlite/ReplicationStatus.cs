namespace Metatron.Sqlite;

/// <summary>
/// A read-only snapshot of durable-replication health (Metatron ADR-0030), from
/// <see cref="SqliteEventStore.GetReplicationStatus"/>. Replication is asynchronous (ADR-0029), so the durable
/// copy lags the local store; this is what a host's readiness probe reads to answer "is the ledger durable
/// enough right now?", and what surfaces a background replication fault (which never disturbs the append path). A
/// closed store still reports it: the durable position its close reached and the head it recorded.
/// </summary>
public sealed record ReplicationStatus
{
    /// <summary>The highest event sequence whose WAL frames have been durably shipped to the sink.</summary>
    public required long DurableSequence { get; init; }

    /// <summary>The local head — the highest appended sequence.</summary>
    public required long LastSequence { get; init; }

    /// <summary>Events appended locally but not yet durably replicated (<see cref="LastSequence"/> − <see cref="DurableSequence"/>).</summary>
    public long Lag => Math.Max(0, LastSequence - DurableSequence);

    /// <summary>True when everything appended locally is durable (<see cref="Lag"/> is zero).</summary>
    public bool IsCaughtUp => Lag == 0;

    /// <summary>True when the background replication pump has faulted, or when the store could not read its head as it
    /// closed (appends are unaffected; see <see cref="FaultMessage"/>).</summary>
    public required bool IsFaulted { get; init; }

    /// <summary>The replication fault message, or <see langword="null"/> while healthy. It names the pump's fault, the
    /// failed head read at close, or both, the pump's fault first.</summary>
    public string? FaultMessage { get; init; }
}
