using MetatronGameKit.Rng;

namespace InkAndEcho.Bookbinder;

/*
  Placement — everything on the page that isn't a wall: the open chambers, the entry, the stairs, and (the hard
  part) the locked puzzle that makes the chapter a real problem to solve.

  The puzzle, guaranteed by construction. Two invariants must hold on every seed: the stairs are unreachable
  until the door and every gate are open, and reachable once they are. In a loopy braided maze you cannot get
  that by dropping a door on a random tile — the loops route around it. So we find the passages that genuinely
  matter: a "critical" passage is one whose removal alone disconnects the entry from the stairs. Every critical
  passage therefore lies on every route to the stairs, which means they are nested in series along the path. We
  place the door on the critical passage nearest the entry and the gates on the ones deeper in — so opening all
  of them (and nothing less) is exactly what unseals the stairs. The keys and plates that open them all sit in
  the outer area you start in, so the chapter is always solvable (a generator invariant the AutoScribe proves).

  Critical passages are found with a bridge-finding depth-first search over the room-cell graph (bridges are
  the tree edges whose subtree the DFS can't otherwise reach); a bridge is "critical" when the stairs lie in
  the subtree it guards. All of it is pure graph work — no RNG — so the feature tiles are the only drawn part.
*/
internal static class Placement
{
    // Chamber placement tuning. A chamber gets this many tries at a spot that overlaps no earlier chamber, and
    // each try consumes draws, so the number is part of the determinism contract.
    private const int MaxChamberPlacementTries = 8;

    // A chamber's side is odd, so it aligns to the room-cell grid: MinChamberSide + 2k for k drawn from
    // [0, ChamberSideSteps), which is 3, 5 or 7.
    private const int MinChamberSide = 3;
    private const int ChamberSideSteps = 3;

    // The braid must leave the maze loopy, not a spindly tree: at most one room cell in this many may be a
    // dead-end, plus one (DeadEndAllowance) so a small maze is not refused for a single dead-end.
    private const int RoomCellsPerDeadEnd = 3;
    private const int DeadEndAllowance = 1;

    // Step 1: stamp a drawn number of open rectangular chambers before the maze is carved. Overlaps are
    // redrawn (which consumes draws — part of the determinism contract). Chambers add open, loopy space; the
    // carve later threads the maze through their room cells so they connect.
    internal static void StampChambers(PageGrid grid, SplitMix64Rng rng, int chamberCount)
    {
        var placed = new List<(int X0, int Y0, int X1, int Y1)>();
        for (var i = 0; i < chamberCount; i++)
        {
            // Up to a few tries to find a non-overlapping spot; each try consumes draws (say so: determinism).
            for (var attempt = 0; attempt < MaxChamberPlacementTries; attempt++)
            {
                // Odd width/height in [3,7] and an odd top-left, so the chamber aligns to the room-cell grid.
                var w = MinChamberSide + (2 * rng.NextInt(ChamberSideSteps));
                var h = MinChamberSide + (2 * rng.NextInt(ChamberSideSteps));
                var x0 = 1 + (2 * rng.NextInt(Math.Max(1, ((grid.Width - 1 - w) / 2) + 1)));
                var y0 = 1 + (2 * rng.NextInt(Math.Max(1, ((grid.Height - 1 - h) / 2) + 1)));
                var x1 = Math.Min(x0 + w - 1, grid.Width - 2);
                var y1 = Math.Min(y0 + h - 1, grid.Height - 2);

                var overlaps = placed.Exists(r => x0 <= r.X1 + 1 && x1 + 1 >= r.X0 && y0 <= r.Y1 + 1 && y1 + 1 >= r.Y0);
                if (overlaps)
                    continue;

                for (var y = y0; y <= y1; y++)
                {
                    for (var x = x0; x <= x1; x++)
                        grid[x, y] = Cell.Floor;
                }

                placed.Add((x0, y0, x1, y1));
                break;
            }
        }
    }

    // Step 4a: the entry — a drawn one of the four grid corners (all room cells).
    internal static Point ChooseEntry(PageGrid grid, SplitMix64Rng rng)
    {
        Point[] corners =
        [
            new(1, 1),
            new(grid.Width - 2, 1),
            new(1, grid.Height - 2),
            new(grid.Width - 2, grid.Height - 2),
        ];
        return corners[rng.NextInt(corners.Length)];
    }

    // Step 4b: the stairs — the farthest room cell from the entry (maximum chase distance; ties by scan order).
    // Restricted to room cells so the exit sits on a clean tile, not the middle of a chamber.
    internal static Point ChooseStairs(PageGrid grid, Point entry)
    {
        var dist = grid.DistanceMap(entry);
        var best = entry;
        var bestDist = -1;
        foreach (var p in grid.RoomCells())
        {
            if (dist.TryGetValue(p, out var d) && d > bestDist)
            {
                best = p;
                bestDist = d;
            }
        }

        return best;
    }

    // The midpoints of the critical passages between entry and stairs, ordered from entry inward (nearest entry
    // first). Empty/short lists mean this layout can't host the puzzle — the caller regenerates.
    internal static List<Point> CriticalPassages(PageGrid grid, Point entry, Point stairs)
    {
        var state = new BridgeState();
        DfsBridges(grid, entry, state);

        var critical = new List<(int Order, Point Mid)>();
        foreach (var (u, v) in state.Bridges)
        {
            // A bridge (u -> child v) is critical when the stairs live in v's subtree — then removing the bridge
            // separates the stairs from the entry, so it lies on every route.
            if (InSubtree(state, v, stairs))
            {
                var mid = new Point(u.X + ((v.X - u.X) / 2), u.Y + ((v.Y - u.Y) / 2));
                critical.Add((state.Discovery[v], mid));
            }
        }

        critical.Sort((a, b) => a.Order.CompareTo(b.Order)); // entry -> stairs order (discovery time increases)
        return critical.ConvertAll(c => c.Mid);
    }

    // Step 5: place the key (opens the door), one plate per gate (each opens its gate), and the ink caches — all
    // in the outer area reachable from the entry with every barrier closed, so the chapter is always solvable.
    // Returns null if there aren't enough distinct outer tiles (regenerate).
    internal static FeatureTiles? PlaceFeatures(
        PageGrid grid,
        SplitMix64Rng rng,
        Point entry,
        Point stairs,
        IReadOnlyList<Point> barriers,
        int gateCount,
        int inkCount)
    {
        var barrierSet = new HashSet<Point>(barriers);
        var outer = grid.Reachable(entry, blocked: barrierSet.Contains);

        // Candidate tiles: outer room cells, never the entry, never a barrier tile.
        var candidates = new List<Point>();
        foreach (var p in outer)
        {
            if (p == entry || p == stairs || barrierSet.Contains(p))
                continue;
            if (grid.IsRoomCell(p)) // a clean tile to stand on / pick up from
                candidates.Add(p);
        }

        candidates.Sort(PointScanOrder.Instance); // scan order, then draw

        var needed = 1 + gateCount + inkCount; // key + one plate per gate + ink caches
        if (candidates.Count < needed)
            return null;

        var key = DrawDistinct(candidates, rng);
        var plates = new Point[gateCount];
        for (var i = 0; i < gateCount; i++)
            plates[i] = DrawDistinct(candidates, rng);
        var ink = new Point[inkCount];
        for (var i = 0; i < inkCount; i++)
            ink[i] = DrawDistinct(candidates, rng);

        return new FeatureTiles(key, plates, ink);
    }

    // The safety-net validation of the whole page against invariants (a)-(f). Construction aims to satisfy them;
    // this proves it, and any failure triggers a regenerate — so a rare degenerate layout never ships.
    internal static bool Validate(Page page)
    {
        var grid = page.Grid;
        var barriers = new HashSet<Point> { page.Lock.DoorTile };
        foreach (var g in page.Gates)
            barriers.Add(g.GateTile);

        // (a) with everything open, the entire floor is one connected space reachable from the entry.
        var allFloor = 0;
        foreach (var _ in grid.FloorCells())
            allFloor++;
        if (grid.Reachable(page.Entry).Count != allFloor)
            return false;

        // (c) stairs reachable with all barriers open; (d) unreachable with all closed (the puzzle is real).
        if (!grid.Reachable(page.Entry).Contains(page.Stairs))
            return false;
        if (grid.Reachable(page.Entry, barriers.Contains).Contains(page.Stairs))
            return false;

        // (b) the key is reachable with its door walled (key-before-door).
        if (!grid.Reachable(page.Entry, p => p == page.Lock.DoorTile).Contains(page.Lock.KeyTile))
            return false;

        // (e) the braid left at least one loop, and dead-ends are not excessive.
        if (!HasLoopAndFewDeadEnds(grid))
            return false;

        // (f) every feature tile is distinct, walkable, and none sits on the entry.
        return FeaturesAreDistinctAndValid(page);
    }

    private static bool HasLoopAndFewDeadEnds(PageGrid grid)
    {
        var nodes = 0;
        var edges = 0;
        var deadEnds = 0;
        foreach (var p in grid.RoomCells())
        {
            if (grid[p] != Cell.Floor)
                continue;
            nodes++;
            var open = 0;
            if (grid.IsFloor(p.X + 1, p.Y))
            {
                edges++;
                open++;
            }

            if (grid.IsFloor(p.X, p.Y + 1))
            {
                edges++;
                open++;
            }

            if (grid.IsFloor(p.X - 1, p.Y))
                open++;
            if (grid.IsFloor(p.X, p.Y - 1))
                open++;
            if (open == 1)
                deadEnds++;
        }

        // Connected graph with edges >= nodes has at least one independent cycle (a loop). Dead-ends capped so
        // the map doesn't degrade into a spindly tree the braid barely touched.
        return edges >= nodes && deadEnds <= (nodes / RoomCellsPerDeadEnd) + DeadEndAllowance;
    }

    private static bool FeaturesAreDistinctAndValid(Page page)
    {
        // Entry is included first, so the distinctness check below also enforces "no feature sits on the
        // entry" (any feature equal to the entry would be a duplicate the HashSet rejects).
        var tiles = new List<Point> { page.Entry, page.Stairs, page.Lock.KeyTile, page.Lock.DoorTile };
        foreach (var g in page.Gates)
        {
            tiles.Add(g.PlateTile);
            tiles.Add(g.GateTile);
        }

        tiles.AddRange(page.Ink);

        var seen = new HashSet<Point>();
        foreach (var t in tiles)
        {
            if (!page.Grid.IsFloor(t))
                return false; // a feature on a wall is a generator bug
            if (!seen.Add(t))
                return false; // a duplicate tile (including a feature landing on the entry)
        }

        return true;
    }

    // Draw and remove a tile from the candidate pool — distinct by construction, deterministic by the draw.
    private static Point DrawDistinct(List<Point> pool, SplitMix64Rng rng)
    {
        var i = rng.NextInt(pool.Count);
        var p = pool[i];
        pool.RemoveAt(i);
        return p;
    }

    private static List<Point> RoomNeighbors(PageGrid grid, Point u)
    {
        var list = new List<Point>(4);
        foreach (var (dx, dy) in PageGrid.RoomDirections)
        {
            var v = new Point(u.X + dx, u.Y + dy);
            if (!grid.IsRoomCell(v))
                continue;
            if (grid.IsFloor(v) && grid.IsFloor(u.X + (dx / 2), u.Y + (dy / 2)))
                list.Add(v);
        }

        return list;
    }

    // Iterative bridge-finding DFS (an explicit stack, so a large grid can't overflow the call stack). Records
    // each bridge as (parent, child) and every node's discovery time + subtree exit time for the subtree test.
    // Each frame holds its neighbor list + a cursor (no IEnumerator to dispose).
    private static void DfsBridges(PageGrid grid, Point root, BridgeState s)
    {
        var stack = new Stack<Frame>();
        stack.Push(new Frame(root, default, hasParent: false, RoomNeighbors(grid, root)));
        s.Discovery[root] = s.Low[root] = s.Timer++;

        while (stack.Count > 0)
        {
            var frame = stack.Peek();
            var advanced = false;
            while (frame.Cursor < frame.Neighbors.Count)
            {
                var v = frame.Neighbors[frame.Cursor];
                frame.Cursor++;
                if (frame.HasParent && v == frame.Parent)
                    continue;
                if (s.Discovery.TryGetValue(v, out var dv))
                {
                    s.Low[frame.Node] = Math.Min(s.Low[frame.Node], dv); // back edge
                }
                else
                {
                    s.Discovery[v] = s.Low[v] = s.Timer++;
                    stack.Push(new Frame(v, frame.Node, hasParent: true, RoomNeighbors(grid, v)));
                    advanced = true;
                    break;
                }
            }

            if (advanced)
                continue;

            s.Exit[frame.Node] = s.Timer++;
            stack.Pop();
            if (frame.HasParent)
            {
                s.Low[frame.Parent] = Math.Min(s.Low[frame.Parent], s.Low[frame.Node]);
                if (s.Low[frame.Node] > s.Discovery[frame.Parent])
                    s.Bridges.Add((frame.Parent, frame.Node));
            }
        }
    }

    private static bool InSubtree(BridgeState s, Point root, Point node) =>
        s.Discovery.TryGetValue(node, out var dn)
        && s.Discovery[root] <= dn
        && s.Exit.TryGetValue(node, out var xn)
        && xn <= s.Exit[root];

    // The tiles Placement hands back for the fold to name.
    internal readonly record struct FeatureTiles(Point Key, IReadOnlyList<Point> Plates, IReadOnlyList<Point> Ink);

    private sealed class Frame(Point node, Point parent, bool hasParent, List<Point> neighbors)
    {
        internal Point Node { get; } = node;

        internal Point Parent { get; } = parent;

        internal bool HasParent { get; } = hasParent;

        internal List<Point> Neighbors { get; } = neighbors;

        internal int Cursor { get; set; }
    }

    private sealed class BridgeState
    {
        internal Dictionary<Point, int> Discovery { get; } = [];

        internal Dictionary<Point, int> Low { get; } = [];

        internal Dictionary<Point, int> Exit { get; } = [];

        internal List<(Point Parent, Point Child)> Bridges { get; } = [];

        internal int Timer { get; set; }
    }
}
