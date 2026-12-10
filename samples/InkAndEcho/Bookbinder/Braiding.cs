using MetatronGameKit.Rng;

namespace InkAndEcho.Bookbinder;

/*
  Braiding — the two classic maze steps, tutorial-commented because they ARE the map:

    Carve  = recursive backtracker (a depth-first spanning tree over the odd "room" cells). It produces a
             perfect maze: every room cell reachable, exactly one path between any two — a tree, no loops.
    Braid  = knock a fraction of the dead-ends through into a neighbor. Each knock adds a loop. Loops are the
             whole point of a chase arena: with a pursuer on your tail you need alternate routes, feints, and
             places to double back. A perfect maze (all dead-ends) would be a death trap; braiding opens it up.

  Determinism contract — the draw order is the seed's grip on the map:
    * Carve draws one value per step to pick a neighbor ordering (one of the 24 permutations of N,E,S,W).
    * Braid draws, per dead-end in row-major scan order, one value "knock it?" and (if so) one "through which
      wall?". Scan order — never hash/enumeration order — keeps it byte-identical across platforms.
  Swap two draws and you get a different, still-deterministic, universe.
*/
internal static class Braiding
{
    // All 24 orderings of the four directions. One carve-step draw indexes this table (the "one draw" shuffle).
    private static readonly int[][] Orderings = BuildPermutations();

    // Recursive backtracker over the odd room cells. Chambers stamped beforehand are already floor; the carve
    // still threads the spanning tree through their room cells (marking them visited), so every chamber is
    // connected to the maze. Iterative with an explicit stack — a deep recursion could blow the call stack on a
    // large grid, and the stack IS the algorithm's "path so far".
    internal static void Carve(PageGrid grid, SplitMix64Rng rng)
    {
        var roomCols = (grid.Width - 1) / 2;
        var roomRows = (grid.Height - 1) / 2;

        // A drawn odd room cell to start from (room cells sit at odd coordinates 1, 3, …).
        var start = new Point(1 + (2 * rng.NextInt(roomCols)), 1 + (2 * rng.NextInt(roomRows)));

        var visited = new bool[grid.Width * grid.Height];
        var stack = new Stack<Point>();
        grid[start] = Cell.Floor;
        visited[Index(grid, start)] = true;
        stack.Push(start);

        while (stack.Count > 0)
        {
            var cur = stack.Peek();
            var ordering = Orderings[rng.NextInt(Orderings.Length)]; // one draw: the neighbor order this step
            var advanced = false;

            foreach (var dirIndex in ordering)
            {
                var (dx, dy) = PageGrid.RoomDirections[dirIndex];
                var nx = cur.X + dx;
                var ny = cur.Y + dy;
                if (!grid.IsRoomCell(nx, ny))
                    continue; // outside the room-cell area
                var next = new Point(nx, ny);
                if (visited[Index(grid, next)])
                    continue;

                // Carve the wall between (the midpoint) and step into the neighbor.
                grid[cur.X + (dx / 2), cur.Y + (dy / 2)] = Cell.Floor;
                grid[next] = Cell.Floor;
                visited[Index(grid, next)] = true;
                stack.Push(next);
                advanced = true;
                break;
            }

            if (!advanced)
                stack.Pop(); // dead-end for the carve: backtrack
        }
    }

    // Knock a `braidFactor` fraction of dead-ends through into a walled neighbor, turning the tree into a
    // loopy chase arena. Dead-ends are collected first (in scan order) so processing one can't perturb the
    // enumeration — one draw decides each knock, keeping the sequence byte-stable.
    internal static void Braid(PageGrid grid, SplitMix64Rng rng, double braidFactor)
    {
        var deadEnds = new List<Point>();
        foreach (var p in grid.RoomCells())
        {
            if (grid[p] == Cell.Floor && OpenPassageCount(grid, p) == 1)
                deadEnds.Add(p);
        }

        foreach (var p in deadEnds)
        {
            if (!rng.Chance(braidFactor))
                continue; // one draw: leave this dead-end alone

            // Candidate directions whose between-wall is still intact and leads to a room cell in bounds.
            var candidates = new List<int>();
            for (var i = 0; i < PageGrid.RoomDirections.Count; i++)
            {
                var (dx, dy) = PageGrid.RoomDirections[i];
                if (!grid.IsRoomCell(p.X + dx, p.Y + dy))
                    continue;
                if (grid[p.X + (dx / 2), p.Y + (dy / 2)] == Cell.Wall)
                    candidates.Add(i);
            }

            if (candidates.Count == 0)
                continue;

            var (kdx, kdy) = PageGrid.RoomDirections[candidates[rng.NextInt(candidates.Count)]]; // one draw: which wall
            grid[p.X + (kdx / 2), p.Y + (kdy / 2)] = Cell.Floor; // knock it through -> a loop
        }
    }

    // How many of a room cell's four orthogonal passages (its midpoints) are open. A dead-end has exactly one.
    private static int OpenPassageCount(PageGrid grid, Point p)
    {
        var count = 0;
        if (grid.IsFloor(p.X, p.Y - 1))
            count++;
        if (grid.IsFloor(p.X + 1, p.Y))
            count++;
        if (grid.IsFloor(p.X, p.Y + 1))
            count++;
        if (grid.IsFloor(p.X - 1, p.Y))
            count++;
        return count;
    }

    private static int Index(PageGrid grid, Point p) => (p.Y * grid.Width) + p.X;

    // Every ordering of {0,1,2,3} (the four direction indices), generated deterministically so one draw can
    // pick a full neighbor shuffle. Order among the 24 is fixed (the same on every run/platform).
    private static int[][] BuildPermutations()
    {
        var result = new List<int[]>();
        Permute([0, 1, 2, 3], 0, result);
        return [.. result];
    }

    private static void Permute(int[] arr, int k, List<int[]> output)
    {
        if (k == arr.Length - 1)
        {
            output.Add([.. arr]);
            return;
        }

        for (var i = k; i < arr.Length; i++)
        {
            (arr[k], arr[i]) = (arr[i], arr[k]);
            Permute(arr, k + 1, output);
            (arr[k], arr[i]) = (arr[i], arr[k]);
        }
    }
}
