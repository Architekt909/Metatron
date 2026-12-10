using System.Buffers.Binary;
using System.Globalization;
using Metatron.Projections;
using Metatron.Snapshots;

namespace Metatron.Samples.Snapshots;

// A running total that can also snapshot itself. IProjection makes it foldable; ISnapshotable lets a store
// capture/restore its derived state as an opaque blob, so a rebuild can resume from a watermark instead of
// folding from sequence 0. The consumer owns the byte encoding — Metatron treats the blob as opaque.
//
// AppliedCount (not part of either contract) is the teaching instrument: it counts Apply calls on this
// instance, so a snapshot-accelerated rebuild visibly folds fewer events than a full one.
internal sealed class SnapshotableCounter : IProjection, ISnapshotable
{
    public string Name => "demo.snapshotable-counter";

    public long Position { get; private set; }

    public long Total { get; private set; }

    public int AppliedCount { get; private set; }

    public void Reset()
    {
        Total = 0;
        Position = 0;
    }

    public void Apply(EventEnvelope @event)
    {
        AppliedCount++;
        Total += long.Parse(@event.Payload, CultureInfo.InvariantCulture);
        Position = @event.Sequence;
    }

    // The snapshot layout: the running Total, then the Position watermark (so the restored instance reports
    // how far it has folded), each a little-endian Int64. A fixed layout, so a blob of any other length is
    // corrupt or from a different projection.
    private const int TotalOffset = 0;
    private const int PositionOffset = sizeof(long);
    private const int StateBytes = 2 * sizeof(long);

    #region scenario-capture-restore
    public byte[] CaptureState()
    {
        var blob = new byte[StateBytes];
        BinaryPrimitives.WriteInt64LittleEndian(blob.AsSpan(TotalOffset), Total);
        BinaryPrimitives.WriteInt64LittleEndian(blob.AsSpan(PositionOffset), Position);
        return blob;
    }

    public void RestoreState(byte[] state)
    {
        ArgumentNullException.ThrowIfNull(state);
        // Fail with a message that names the snapshot, not a bare out-of-range read from BinaryPrimitives.
        if (state.Length != StateBytes)
        {
            throw new ArgumentException(
                $"The '{Name}' snapshot is {state.Length} bytes; this projection's state is exactly {StateBytes} bytes. " +
                "The snapshot is corrupt or was taken by a different projection.",
                nameof(state));
        }

        Total = BinaryPrimitives.ReadInt64LittleEndian(state.AsSpan(TotalOffset));
        Position = BinaryPrimitives.ReadInt64LittleEndian(state.AsSpan(PositionOffset));
    }
    #endregion
}
