using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using InkAndEcho.Bookbinder;

namespace InkAndEcho.Projection;

/*
  SnapshotCodec — the tiny, deterministic binary format the campaign's snapshot blob is written in (ADR-0090).

  Why hand-rolled rather than JSON? That is the question to ask of any format in this repo: the blob is not a
  contract with anybody. Metatron stores it verbatim and never inspects it (ADR-0001), nothing outside this sample
  reads it, and a stale one is refused by version rather than migrated (ADR-0064). What it must be is byte-stable -
  two captures of identical state must produce identical bytes, or a snapshot cannot be compared, cached or reasoned
  about - and fixed-width little-endian with explicitly sorted collections is the shortest way to guarantee that.
  JSON would add a dependency on property ordering and number formatting for no benefit here.

  Every collection is sorted on the way out. Dictionary and HashSet iteration order is an implementation detail, so
  an unsorted write would make two captures of the same state differ and the byte-stability test would be right to
  fail. Three of this sample's own Snapshot() methods already sort for the same reason.
*/
internal sealed class SnapshotWriter
{
    private readonly List<byte> _bytes = [];

    internal void Int(int value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        _bytes.AddRange(buffer);
    }

    internal void Long(long value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(buffer, value);
        _bytes.AddRange(buffer);
    }

    internal void ULong(ulong value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(buffer, value);
        _bytes.AddRange(buffer);
    }

    internal void Bool(bool value) => _bytes.Add(value ? (byte)1 : (byte)0);

    internal void Text(string value)
    {
        var utf8 = Encoding.UTF8.GetBytes(value);
        Int(utf8.Length);
        _bytes.AddRange(utf8);
    }

    internal void Tile(Point value)
    {
        Int(value.X);
        Int(value.Y);
    }

    // A collection's COUNT first, then its items in the order the caller sorted them. The count is what lets the
    // reader stop without a sentinel, and a sentinel in a binary format is how a truncated blob reads as valid.
    internal void Count(int count) => Int(count);

    internal byte[] ToArray() => [.. _bytes];
}

internal sealed class SnapshotReader(byte[] bytes)
{
    private readonly byte[] _bytes = bytes;
    private int _at;

    internal int Int()
    {
        var value = BinaryPrimitives.ReadInt32LittleEndian(Take(sizeof(int)));
        return value;
    }

    internal long Long() => BinaryPrimitives.ReadInt64LittleEndian(Take(sizeof(long)));

    internal ulong ULong() => BinaryPrimitives.ReadUInt64LittleEndian(Take(sizeof(ulong)));

    // The writer puts down 0 or 1 and nothing else, so any other byte is damage. Read as false, it would restore a
    // plausible-but-wrong flag instead of being refused like every other malformed field.
    internal bool Bool() => Take(1)[0] switch
    {
        0 => false,
        1 => true,
        var other => throw new InvalidOperationException(
            string.Create(CultureInfo.InvariantCulture, $"A snapshot blob held {other} where a flag (0 or 1) belongs.")),
    };

    internal string Text()
    {
        var length = Int();
        if (length < 0)
            throw new InvalidOperationException("A snapshot blob declared a negative string length.");
        return Encoding.UTF8.GetString(Take(length));
    }

    internal Point Tile() => new(Int(), Int());

    // A count that cannot be trusted is the whole attack surface of a hand-rolled binary reader: a corrupt blob
    // claiming two billion entries would allocate until the process died. So a count is bounded by what is left to
    // read - every item costs at least one byte - and a blob claiming more is refused as damaged. The blob is
    // authenticated (AES-GCM) before it reaches this reader, so only a writer bug can produce one, and the refusal
    // surfaces as an error rather than restoring a guess.
    internal int Count()
    {
        var count = Int();
        if (count < 0 || count > _bytes.Length - _at)
            throw new InvalidOperationException("A snapshot blob declared more entries than it could possibly hold.");
        return count;
    }

    // Nothing may be left over. A blob whose fields all read cleanly but which still has bytes after them is not the
    // blob this version writes, and restoring from it would seed plausible-but-wrong state - the exact failure
    // ADR-0064's version check exists to prevent, arriving by a different door.
    internal void ExpectEnd()
    {
        if (_at != _bytes.Length)
            throw new InvalidOperationException("A snapshot blob had trailing bytes after its last field.");
    }

    private ReadOnlySpan<byte> Take(int count)
    {
        // Subtraction, not `_at + count`, so a huge count cannot overflow past the check (the same form as Count).
        if (count < 0 || count > _bytes.Length - _at)
            throw new InvalidOperationException("A snapshot blob ended in the middle of a field.");
        var span = _bytes.AsSpan(_at, count);
        _at += count;
        return span;
    }
}
