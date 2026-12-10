using System.Buffers.Binary;
using System.Text.Json;
using Metatron.Projections;
using Metatron.Snapshots;

namespace Metatron.Tests.Fakes;

/// <summary>
/// A <see cref="SummingProjection"/> that also supports snapshotting (Metatron ADR-0007): it captures and
/// restores its (Sum, Position) as a fixed 16-byte little-endian blob. Used to prove replay-from-snapshot
/// equals full replay, including after the prefix is truncated.
/// </summary>
internal sealed class SnapshotableSum : IProjection, ISnapshotable
{
    public string Name => "test.snapsum";

    public long Position { get; private set; }

    public long Sum { get; private set; }

    public void Reset()
    {
        Position = 0;
        Sum = 0;
    }

    public void Apply(EventEnvelope @event)
    {
        using var doc = JsonDocument.Parse(@event.Payload);
        Sum += doc.RootElement.GetProperty("n").GetInt64();
        Position = @event.Sequence;
    }

    public byte[] CaptureState()
    {
        var buffer = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(buffer, Sum);
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(8), Position);
        return buffer;
    }

    public void RestoreState(byte[] state)
    {
        Sum = BinaryPrimitives.ReadInt64LittleEndian(state);
        Position = BinaryPrimitives.ReadInt64LittleEndian(state.AsSpan(8));
    }
}
