namespace Metatron.Snapshots;

/// <summary>
/// An optional capability a <see cref="Projections.IProjection"/> implements to support snapshotting
/// (Metatron ADR-0007): it serializes its own derived state to an opaque blob and restores from one. The
/// consumer owns the byte encoding — Metatron treats the blob as opaque. Implement this alongside
/// <see cref="Projections.IProjection"/> so <see cref="Projections.Replayer.RebuildFromSnapshot"/> can resume
/// from a snapshot instead of folding from sequence 0.
/// </summary>
public interface ISnapshotable
{
    /// <summary>
    /// Serializes the current derived state to an opaque blob. The projection's current
    /// <see cref="Projections.IProjection.Position"/> is captured as the snapshot watermark; encode anything
    /// else needed to restore exactly (including Position itself if the projection exposes it on restore).
    /// </summary>
    byte[] CaptureState();

    /// <summary>Restores derived state from a blob previously returned by <see cref="CaptureState"/>.</summary>
    void RestoreState(byte[] state);

    /// <summary>
    /// The schema/logic version of the state this projection captures and restores (Metatron ADR-0064). Bump it
    /// whenever a change to the state's shape or the fold logic makes an old snapshot unsafe to restore into the
    /// new code. The consumer copies it into <see cref="Snapshot.StateVersion"/> when it builds the snapshot, and
    /// on restore the replayer refuses a snapshot whose stored version differs — forcing a full rebuild from events instead of silently loading a stale-format blob. The default
    /// <c>0</c> is the unversioned policy (no drift protection, behavior unchanged from before ADR-0064); override
    /// it to opt in. A default interface implementation, so existing <see cref="ISnapshotable"/> projections need
    /// no change.
    /// </summary>
    int StateVersion => 0;
}
