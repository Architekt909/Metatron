using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Metatron;
using Metatron.Snapshots;

namespace InkAndEcho.Composition;

/*
  EncryptedSnapshotStore — a decorator that keeps the snapshot cache as destroyable as the log it summarizes
  (ADR-0090).

  Why this exists: a snapshot cache is more than "save a blob on each descent". Metatron's own
  crypto-shredding spec says a snapshot embedding a shredded scope's payload must be rebuilt or rewritten by the
  consumer, because the library stores the blob verbatim and outside the key envelope. Ink & Echo's blob unavoidably
  embeds one: the shred mechanic requires the fold to keep per-chapter provenance so a later shred can subtract it, so
  the blob carries the turn-by-turn history of the very floor the player is about to erase. A shred purges the
  snapshots from the live database — and `PRAGMA secure_delete=ON` means those pages are genuinely zeroed — but it
  cannot reach a vault replica that already shipped the frame.

  So the blob is AES-GCM under a key of its own, and the shred destroys that key. After that the replica still holds
  the bytes and nobody can read them, which is the same guarantee the chapter's own events get. Erasure outranks the
  cache.

  Two more problems the tag solves for free, both real gaps rather than theory:
    * The library guards a snapshot's version, not its bytes — there is no checksum anywhere in the snapshot path — so
      a flipped byte would surface as an exception from the middle of a reader during boot.
    * The `snapshots` table is outside the tamper chain: `VerifyIntegrity` walks events only, so the boot Oath cannot
      speak for a snapshot at all. A forged blob would pass every check the game makes.
  A GCM tag answers both: it fails closed, and this decorator turns that failure into "no snapshot", which the caller
  already knows how to handle by folding the log from zero. That is the whole fallback, and it is always correct.

  The tag also covers the row the blob sits in. The projection name, the watermark and the state version are bound as
  associated data, so a valid blob copied into another snapshot row fails to open rather than restoring one
  moment's state as another's. Blobs sealed before that binding do not open either, and they carry the previous
  CampaignState.StateVersion, so the boot never offers them; both paths end in the same full fold.
*/
internal sealed class EncryptedSnapshotStore(ISnapshotStore inner, IKeyProvider keys, string keyName) : ISnapshotStore
{
    // 96-bit nonce and a 128-bit tag: the sizes AES-GCM is specified for, and the ones .NET's own defaults use.
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    private readonly ISnapshotStore _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly IKeyProvider _keys = keys ?? throw new ArgumentNullException(nameof(keys));
    private readonly string _keyName = keyName;

    public void Save(Snapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _inner.Save(snapshot with { State = Seal(snapshot) });
    }

    public Snapshot? TryLoadLatest(string projectionName) => Open(_inner.TryLoadLatest(projectionName));

    public Snapshot? TryLoadLatestBefore(string projectionName, long throughSequence) =>
        Open(_inner.TryLoadLatestBefore(projectionName, throughSequence));

    public Snapshot? TryLoad(string projectionName, long throughSequence) =>
        Open(_inner.TryLoad(projectionName, throughSequence));

    // List returns whole snapshots, so each one is opened on the way out - a caller enumerating them must see
    // readable state or nothing, never sealed bytes it would try to restore.
    public IReadOnlyList<Snapshot> List(string projectionName) =>
        [.. _inner.List(projectionName).Select(Open).OfType<Snapshot>()];

    // ListInfo is metadata only (ADR-0087) - no blob, so nothing to open, and it is what the shred purge enumerates.
    public IReadOnlyList<SnapshotInfo> ListInfo(string projectionName) => _inner.ListInfo(projectionName);

    public void Delete(string projectionName, long throughSequence) => _inner.Delete(projectionName, throughSequence);

    // nonce || ciphertext || tag, in one blob, because the store takes one byte array and the framing has to be
    // self-describing. The nonce is fresh per save: reusing one under the same key is the single way to break GCM.
    private byte[] Seal(Snapshot snapshot)
    {
        var plaintext = snapshot.State;
        var key = _keys.GetOrCreateKey(_keyName);
        var blob = new byte[NonceBytes + plaintext.Length + TagBytes];
        var nonce = blob.AsSpan(0, NonceBytes);
        RandomNumberGenerator.Fill(nonce);
        using var gcm = new AesGcm(key, TagBytes);
        gcm.Encrypt(
            nonce,
            plaintext,
            blob.AsSpan(NonceBytes, plaintext.Length),
            blob.AsSpan(NonceBytes + plaintext.Length, TagBytes),
            AssociatedData(snapshot));
        return blob;
    }

    // A blob that will not open is not an error, it is an absent snapshot. Four ways it happens and all four mean the
    // same thing to the caller: the key was destroyed by a shred (the point of the design), the bytes were tampered
    // with or corrupted, the blob was moved from the row it was sealed for, or an older build sealed it without the
    // row binding. Returning null makes the Replayer fold the log from zero, which is always correct and is the
    // reason this degradation is safe rather than merely convenient.
    //
    // Only a failed tag means that. A destroyed key is one of its causes: the provider mints a fresh, unrelated key
    // for the name on the next request, so a blob sealed under the old one fails its tag like any forgery. A keystore
    // that cannot hand over a key at all is a different thing, a fault: it throws from GetOrCreateKey, outside the
    // catch, and reaches the player. Swallowed, it would read as "no snapshot" on every boot, forever, silently.
    private Snapshot? Open(Snapshot? snapshot)
    {
        if (snapshot is null)
            return null;
        if (snapshot.State.Length < NonceBytes + TagBytes)
            return null;

        var key = _keys.GetOrCreateKey(_keyName);
        var cipherLength = snapshot.State.Length - NonceBytes - TagBytes;
        var plaintext = new byte[cipherLength];
        using var gcm = new AesGcm(key, TagBytes);
        try
        {
            gcm.Decrypt(
                snapshot.State.AsSpan(0, NonceBytes),
                snapshot.State.AsSpan(NonceBytes, cipherLength),
                snapshot.State.AsSpan(NonceBytes + cipherLength, TagBytes),
                plaintext,
                AssociatedData(snapshot));
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }

        return snapshot with { State = plaintext };
    }

    // What the tag binds besides the bytes: the row's projection name, watermark and state version. None of them is
    // secret or stored in the blob (they are the row's own columns); binding them means a blob opens only in the row
    // it was sealed for. Moved to a later watermark, a blob would otherwise restore an earlier state and the fold
    // would skip every event in between.
    //
    // Layout: name length (int32 LE) || name (UTF-8) || watermark (int64 LE) || state version (int32 LE). The length
    // prefix keeps the encoding unambiguous, so no two rows produce the same bytes.
    private static byte[] AssociatedData(Snapshot snapshot)
    {
        var name = Encoding.UTF8.GetBytes(snapshot.ProjectionName);
        var data = new byte[sizeof(int) + name.Length + sizeof(long) + sizeof(int)];
        var span = data.AsSpan();
        BinaryPrimitives.WriteInt32LittleEndian(span, name.Length);
        name.CopyTo(span[sizeof(int)..]);
        BinaryPrimitives.WriteInt64LittleEndian(span[(sizeof(int) + name.Length)..], snapshot.ThroughSequence);
        BinaryPrimitives.WriteInt32LittleEndian(span[(sizeof(int) + name.Length + sizeof(long))..], snapshot.StateVersion);
        return data;
    }
}
