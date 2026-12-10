using System.Globalization;
using InkAndEcho.Events;
using Metatron.Serialization;

namespace InkAndEcho.Projection;

/*
  ChapterBoard — the open/closed state of the current chapter's objects (doors, gates, plates), folded from
  their object-stream events. It resets when the player enters a new chapter, so it always reflects the floor
  you are standing on. (A margin-scrub into a past, now-shredded chapter rebuilds this over tombstoned object
  events, which the tombstone guard in CampaignState skips — so the past chapter's doors read closed again:
  erasure outranks time travel.)

  There is no per-chapter aggregation here as there is in ScribeProjection/EchoProjection, because the board is
  only ever the current chapter's, and you can only shred a finished (past) chapter — never the current one.
*/
internal sealed class ChapterBoard
{
    private readonly Dictionary<string, bool> _doors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _gates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _plates = new(StringComparer.Ordinal);

    // Fold a typed event. The caller (CampaignState) has already applied the tombstone guard and deserialized.
    internal void Apply(IEvent evt)
    {
        switch (evt)
        {
            case ChapterEntered:
                _doors.Clear();
                _gates.Clear();
                _plates.Clear();
                break;
            case DoorOpened d:
                _doors[d.DoorKey] = true;
                break;
            case PlatePressed p:
                _plates[p.PlateKey] = true;
                break;
            case GateMoved g:
                _gates[g.GateKey] = g.Open;
                break;
            default:
                break; // not an object transition — nothing for the board
        }
    }

    internal bool IsDoorOpen(string id) => _doors.TryGetValue(id, out var open) && open;

    internal bool IsGateOpen(string id) => _gates.TryGetValue(id, out var open) && open;

    internal bool IsPlatePressed(string id) => _plates.TryGetValue(id, out var pressed) && pressed;

    // A canonical, deterministic fragment for the state snapshot: the sorted ids of open doors/gates and
    // pressed plates. Sorting is what keeps the golden byte-stable regardless of dictionary iteration order.
    internal string Snapshot()
    {
        var doors = OpenIds(_doors);
        var gates = OpenIds(_gates);
        var plates = OpenIds(_plates);
        return string.Create(CultureInfo.InvariantCulture, $"doors=[{doors}] gates=[{gates}] plates=[{plates}]");
    }

    private static string OpenIds(Dictionary<string, bool> map)
    {
        var open = new List<string>();
        foreach (var (id, isOpen) in map)
        {
            if (isOpen)
                open.Add(id);
        }

        open.Sort(StringComparer.Ordinal);
        return string.Join(",", open);
    }

    // Snapshot capture (ADR-0090). The whole map, including the `false` entries: Snapshot() exports only the open
    // ids because that is all a reader needs, but a blob that dropped the closed ones would restore a board that has
    // never seen those objects - which reads the same through IsGateOpen and differs the moment something asks
    // whether an id is known at all.
    internal void Write(SnapshotWriter w)
    {
        ArgumentNullException.ThrowIfNull(w);
        WriteMap(w, _doors);
        WriteMap(w, _gates);
        WriteMap(w, _plates);

        static void WriteMap(SnapshotWriter w, Dictionary<string, bool> map)
        {
            w.Count(map.Count);
            foreach (var (id, open) in map.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                w.Text(id);
                w.Bool(open);
            }
        }
    }

    internal void Read(SnapshotReader r)
    {
        ArgumentNullException.ThrowIfNull(r);
        ReadMap(r, _doors);
        ReadMap(r, _gates);
        ReadMap(r, _plates);

        static void ReadMap(SnapshotReader r, Dictionary<string, bool> map)
        {
            map.Clear();
            for (var i = r.Count(); i > 0; i--)
                map[r.Text()] = r.Bool();
        }
    }
}
