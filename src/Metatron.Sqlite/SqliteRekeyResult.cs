namespace Metatron.Sqlite;

/// <summary>
/// The outcome of <see cref="SqliteEventStore.RekeyAsync"/> (Metatron ADR-0075) and
/// <see cref="SqliteEventStore.MigrateToRawKeyAsync"/> (ADR-0102). A completed re-key reports
/// <see cref="Performed"/> = <see langword="true"/> with the head/event counts of the re-verified target; a re-run that
/// finds the ledger already re-keyed under the new keys reports <see cref="Performed"/> = <see langword="false"/> (a
/// clean idempotent no-op). The opaque key-version labels supplied in the request are echoed back so a consumer can
/// record its own key-version history (Metatron persists none).
/// </summary>
public sealed record SqliteRekeyResult
{
    /// <summary>
    /// True when this call re-keyed the ledger; false when it was an idempotent no-op because the ledger was already
    /// re-keyed under the new keys — either an in-place re-run (the source no longer opens under the current keys) or a
    /// distinct target that already exists, verifies under the new keys, and matches the source in six facts: the
    /// replayed events, stream versions, schema version, sequence high-water, head sequence and event count. Snapshots,
    /// checkpoints, the tombstones of shredded streams and idempotency keys are not compared, so false does not prove the
    /// target holds them.
    /// </summary>
    public required bool Performed { get; init; }

    /// <summary>The ledger's head sequence (its highest global sequence), unchanged by the re-key — the identity invariant.</summary>
    public required long HeadSequence { get; init; }

    /// <summary>The number of events in the re-keyed (or already-re-keyed) ledger.</summary>
    public required long EventCount { get; init; }

    /// <summary>How many per-stream wrapped data keys were re-wrapped from the old payload master to the new
    /// one (0 when payloads are unencrypted or on an idempotent no-op).</summary>
    public required long StreamKeysRewrapped { get; init; }

    /// <summary>The opaque <c>PriorKeyVersion</c> label from the request, echoed verbatim (null if none was supplied).</summary>
    public string? PriorKeyVersion { get; init; }

    /// <summary>The opaque <c>NewKeyVersion</c> label from the request, echoed verbatim (null if none was supplied).</summary>
    public string? NewKeyVersion { get; init; }
}
