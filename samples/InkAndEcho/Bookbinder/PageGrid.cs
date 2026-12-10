namespace InkAndEcho.Bookbinder;

// A tile coordinate. (0,0) is top-left; y grows downward (screen coordinates), which is why "north" is dy=-1.
internal readonly record struct Point(int X, int Y);

internal enum Cell : byte
{
    Wall,
    Floor,
}

// Row-major scan order for tiles: by row (Y), then by column (X). It is the tie-break the whole determinism
// contract rests on, so every sort of tiles uses this one comparer rather than its own copy of the rule.
internal sealed class PointScanOrder : IComparer<Point>
{
    internal static PointScanOrder Instance { get; } = new();

    public int Compare(Point x, Point y) => x.Y != y.Y ? x.Y.CompareTo(y.Y) : x.X.CompareTo(y.X);
}

/*
  PageGrid — the static walls-and-floors of one chapter map, plus the only graph code in the game: breadth-
  first search. Everything the generator needs to reason about "can you get from here to there?" runs through
  Reachable / DistanceMap, and the puzzle invariants are all BFS questions (see Placement.Validate). Doors
  and gates are floor tiles here (the passage physically exists); whether one is currently blocked is a
  game-logic overlay folded from events, which the generator's validation models by passing a `blocked`
  predicate to Reachable.

  BFS is deterministic (a FIFO queue over a fixed neighbor order), and every tie is broken by row-major scan
  order (PointScanOrder) — so the same grid always yields the same answers, on every platform. That determinism
  is what lets the goldens exist.

  The maze is carved over room cells: the tiles at odd coordinates inside the border. Two room cells are
  neighbours two tiles apart, and the wall between them is their midpoint.
*/
internal sealed class PageGrid
{
    // To a room-cell neighbour two tiles away, in fixed N, E, S, W order. The generator's draws index this table,
    // so its order is part of the determinism contract.
    internal static readonly IReadOnlyList<(int Dx, int Dy)> RoomDirections = [(0, -2), (2, 0), (0, 2), (-2, 0)];

    private readonly Cell[] _cells;

    internal PageGrid(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 3);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 3);
        Width = width;
        Height = height;
        _cells = new Cell[width * height]; // all Wall (Cell.Wall == 0) until carved
    }

    internal int Width { get; }

    internal int Height { get; }

    internal Cell this[int x, int y]
    {
        get => _cells[(y * Width) + x];
        set => _cells[(y * Width) + x] = value;
    }

    internal Cell this[Point p]
    {
        get => this[p.X, p.Y];
        set => this[p.X, p.Y] = value;
    }

    internal bool InBounds(int x, int y) => x >= 0 && x < Width && y >= 0 && y < Height;

    internal bool IsFloor(int x, int y) => InBounds(x, y) && this[x, y] == Cell.Floor;

    internal bool IsFloor(Point p) => IsFloor(p.X, p.Y);

    // A room cell: odd coordinates inside the one-tile border, where the maze's nodes sit.
    internal bool IsRoomCell(int x, int y) => x >= 1 && x <= Width - 2 && y >= 1 && y <= Height - 2 && x % 2 == 1 && y % 2 == 1;

    internal bool IsRoomCell(Point p) => IsRoomCell(p.X, p.Y);

    // Every room cell, walls included, in row-major scan order (the order the generator's draws follow).
    internal IEnumerable<Point> RoomCells()
    {
        for (var y = 1; y <= Height - 2; y += 2)
        {
            for (var x = 1; x <= Width - 2; x += 2)
                yield return new Point(x, y);
        }
    }

    // The four orthogonal in-bounds neighbors of p, in fixed N, E, S, W order.
    internal IEnumerable<Point> Neighbors(Point p)
    {
        if (p.Y - 1 >= 0)
            yield return new Point(p.X, p.Y - 1);
        if (p.X + 1 < Width)
            yield return new Point(p.X + 1, p.Y);
        if (p.Y + 1 < Height)
            yield return new Point(p.X, p.Y + 1);
        if (p.X - 1 >= 0)
            yield return new Point(p.X - 1, p.Y);
    }

    // Every floor tile, in row-major scan order (the canonical order all ties are broken by).
    internal IEnumerable<Point> FloorCells()
    {
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                if (this[x, y] == Cell.Floor)
                    yield return new Point(x, y);
            }
        }
    }

    // The set of floor tiles reachable from `start` by orthogonal steps, treating any tile for which
    // `blocked` returns true as impassable (a closed door/gate). `start` itself is included if it is floor and
    // not blocked. This one method answers every reachability invariant.
    internal HashSet<Point> Reachable(Point start, Func<Point, bool>? blocked = null)
    {
        var seen = new HashSet<Point>();
        if (!IsFloor(start) || (blocked?.Invoke(start) ?? false))
            return seen;

        var queue = new Queue<Point>();
        seen.Add(start);
        queue.Enqueue(start);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            foreach (var next in Neighbors(cur))
            {
                if (IsFloor(next) && !(blocked?.Invoke(next) ?? false) && seen.Add(next))
                    queue.Enqueue(next);
            }
        }

        return seen;
    }

    // BFS distance from `from` to every reachable floor tile.
    internal Dictionary<Point, int> DistanceMap(Point from, Func<Point, bool>? blocked = null)
    {
        var dist = new Dictionary<Point, int>();
        if (!IsFloor(from) || (blocked?.Invoke(from) ?? false))
            return dist;

        var queue = new Queue<Point>();
        dist[from] = 0;
        queue.Enqueue(from);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            var nextDist = dist[cur] + 1;
            foreach (var next in Neighbors(cur))
            {
                if (IsFloor(next) && !(blocked?.Invoke(next) ?? false) && !dist.ContainsKey(next))
                {
                    dist[next] = nextDist;
                    queue.Enqueue(next);
                }
            }
        }

        return dist;
    }
}
