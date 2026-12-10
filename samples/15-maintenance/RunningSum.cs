using System.Buffers.Binary;
using System.Globalization;
using Metatron.Projections;
using Metatron.Snapshots;

namespace Metatron.Samples.Maintenance;

// A snapshotable running total. The snapshot is what makes truncation safe: TruncateBelow refuses to drop a
// prefix unless a snapshot proves that prefix is reconstructable, and RebuildTo then resumes from the
// snapshot across the gap the truncation opened.
internal sealed class RunningSum : IProjection, ISnapshotable
{
    public string Name => "demo.running-sum";

    public long Position { get; private set; }

    public long Total { get; private set; }

    public void Reset()
    {
        Total = 0;
        Position = 0;
    }

    public void Apply(EventEnvelope @event)
    {
        Total += long.Parse(@event.Payload, CultureInfo.InvariantCulture);
        Position = @event.Sequence;
    }

    // The snapshot layout: Total, then Position, each a little-endian Int64. A fixed layout, so a blob of any
    // other length is corrupt or from a different projection.
    private const int TotalOffset = 0;
    private const int PositionOffset = sizeof(long);
    private const int StateBytes = 2 * sizeof(long);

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
}
