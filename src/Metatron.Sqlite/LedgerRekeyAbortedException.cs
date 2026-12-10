using System.Diagnostics.CodeAnalysis;

namespace Metatron.Sqlite;

/// <summary>Why a <see cref="SqliteEventStore.RekeyAsync"/> refused to produce a re-keyed ledger (Metatron ADR-0075).</summary>
public enum RekeyAbortReason
{
    /// <summary>The source could not be opened under the supplied current keys (wrong current password / chain /
    /// payload key, or the file is not a Metatron database), and, for an in-place re-key, it did not already open under
    /// the new keys either; or its schema is newer than this release reads (the inner exception is then a
    /// <see cref="StoreSchemaVersionException"/>). No target was produced and no event of the source was
    /// changed.</summary>
    SourceUnopenable,

    /// <summary>The source opened but failed full <see cref="SqliteEventStore.VerifyIntegrity(long, long)"/> (a broken
    /// hash chain, a tampered payload, or a truncated/altered head): re-keying a tampered ledger would launder the
    /// tamper, so it is refused. No target was produced and no event of the source was changed; opening the source as a
    /// store brought its schema up to this release's, as any writable open does.</summary>
    SourceIntegrityFailed,

    /// <summary>The re-keyed target was built but failed its own fail-closed re-verification (full integrity check, a
    /// full decode of every event under the new keys, or the identity/replay equality vs the source). The half-built
    /// target was discarded; the source is untouched.</summary>
    TargetVerificationFailed,
}

/// <summary>
/// Thrown by <see cref="SqliteEventStore.RekeyAsync"/> when a faithful, identity-preserving ledger re-key cannot be
/// completed (Metatron ADR-0075). The operation is fail-closed and build-then-swap: it verifies the source first and
/// only ever places a target that re-verifies, so this exception always means <b>no target was produced (or the
/// half-built target was discarded) and the source is intact</b>. <see cref="Reason"/> classifies the abort and
/// <see cref="FirstDivergenceSequence"/> carries the first failing sequence when the cause is an integrity check.
/// Vendor errors (SQLite3MultipleCiphers / SQLite) are translated into an actionable message and never leak raw.
/// <see cref="SqliteEventStore.MigrateToRawKeyAsync"/> (ADR-0102) raises it too; it rewrites the file in place, so its
/// message states whether the log is still under the current key or already under the new one.
/// </summary>
[SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
    Justification = "Re-key raises this with a classified reason + actionable message it composes itself; the "
        + "message-only base shapes are never used (mirrors IncompleteRestoreException).")]
public sealed class LedgerRekeyAbortedException : InvalidOperationException
{
    /// <summary>The classified reason the re-key was aborted.</summary>
    public RekeyAbortReason Reason { get; }

    /// <summary>The first sequence at which an integrity check diverged, when known (only for integrity-based aborts).</summary>
    public long? FirstDivergenceSequence { get; }

    /// <summary>Creates the exception with a classified reason, an actionable message, and an optional inner cause.</summary>
    public LedgerRekeyAbortedException(
        RekeyAbortReason reason, string message, long? firstDivergenceSequence = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Reason = reason;
        FirstDivergenceSequence = firstDivergenceSequence;
    }
}
