using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using InkAndEcho.Engine;
using MetatronGameKit.Rng;

namespace InkAndEcho.Bookbinder;

// A locked door and the key that opens it. Id names the door's object stream suffix ("chNN.door.<id>"); the
// key is picked up into inventory (there is no key stream — a key is a fact in the fold, not an object).
internal readonly record struct Lock(string Id, Point KeyTile, Point DoorTile);

// A gate and the pressure plate that opens it (the plate latches the gate open). Id names both object streams
// ("chNN.plate.<id>" and "chNN.gate.<id>").
internal readonly record struct Gate(string Id, Point PlateTile, Point GateTile);

// A generated chapter map: the walls-and-floors grid plus where everything sits, and a manifest hash that pins
// the layout so replay/verify can prove the floor the player walked is the floor the seed produces.
internal sealed record Page(
    int Chapter,
    PageGrid Grid,
    Point Entry,
    Point Stairs,
    Lock Lock,
    IReadOnlyList<Gate> Gates,
    IReadOnlyList<Point> Ink,
    string ManifestHash);

/*
  Bindery — the Bookbinder's workshop: the orchestrator that turns a chapter number + the campaign seed into a
  Page. It owns the ONE documented draw order (which IS the determinism contract), and the outer regenerate
  loop: each attempt gets a fresh, independent DeriveChild seed, and the first attempt that validates is the
  chapter. Because generation aims to satisfy the invariants by construction (see Placement), the first attempt
  almost always succeeds; the loop is a safety ceiling for the rare degenerate layout.

  (The class is `Bindery`, not `Bookbinder`, only so it doesn't collide with its namespace — a class named for
  its own namespace can't be referenced unqualified. The folder and fiction keep the "Bookbinder" name.)

  This is the small, bespoke teaching generator ADR-0080 calls for — not a heavyweight external kernel. It
  needs no field-of-view, pathfinding, or combat; the open page is full-information by design (you are reading
  a book), and the only graph work is BFS + bridge-finding.
*/
internal static class Bindery
{
    // Generate chapter `chapter`'s page. `campaignRng` is the run's master generator; the chapter derives its
    // own independent sub-stream from it, and each attempt derives a further independent sub-stream.
    internal static Page Bind(int chapter, SplitMix64Rng campaignRng)
    {
        ArgumentNullException.ThrowIfNull(campaignRng);
        var chapterRng = campaignRng.DeriveChild((ulong)chapter);

        for (var attempt = 0; attempt < GameRules.MaxGenerationAttempts; attempt++)
        {
            var page = TryBuild(chapter, chapterRng.DeriveChild((ulong)attempt));
            if (page is not null)
                return page;
        }

        throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
            $"The Bookbinder could not stitch a valid chapter {chapter} in {GameRules.MaxGenerationAttempts} attempts. This is a generator bug (the invariants should be satisfiable on every seed), not a bad seed."));
    }

    private static Page? TryBuild(int chapter, SplitMix64Rng rng)
    {
        var grid = new PageGrid(GameRules.GridWidth(chapter), GameRules.GridHeight(chapter));

        // --- The draw order (the determinism contract). Each step consumes draws in a fixed sequence. ---
        var chamberCount = GameRules.MinChambers + rng.NextInt(GameRules.MaxChambers - GameRules.MinChambers + 1);
        Placement.StampChambers(grid, rng, chamberCount);       // 1. open chambers
        Braiding.Carve(grid, rng);                              // 2. perfect maze
        Braiding.Braid(grid, rng, GameRules.BraidFactor(chapter)); // 3. knock loops
        var entry = Placement.ChooseEntry(grid, rng);          // 4a. entry corner
        var stairs = Placement.ChooseStairs(grid, entry);      // 4b. farthest room cell (zero draws)

        // 5. the locked puzzle: find critical passages (pure graph work), then place feature tiles (drawn).
        var gateCount = GameRules.GatesInChapter(chapter);
        var barrierCount = gateCount + 1; // the gates plus the one door
        var critical = Placement.CriticalPassages(grid, entry, stairs);
        if (critical.Count < barrierCount)
            return null; // this layout can't host the puzzle in series — regenerate

        var doorTile = critical[0];                 // nearest the entry: the door
        var gateTiles = critical.GetRange(1, gateCount); // deeper in, toward the stairs: the gates

        var features = Placement.PlaceFeatures(grid, rng, entry, stairs, critical.GetRange(0, barrierCount), gateCount, GameRules.InkCaches(chapter));
        if (features is not { } f)
            return null; // not enough distinct outer tiles — regenerate

        var gates = new List<Gate>(gateCount);
        for (var i = 0; i < gateCount; i++)
            gates.Add(new Gate(GateId(i), f.Plates[i], gateTiles[i]));

        var page = new Page(chapter, grid, entry, stairs, new Lock("main", f.Key, doorTile), gates, f.Ink, ManifestHash: string.Empty);

        return Placement.Validate(page)
            ? page with { ManifestHash = ComputeManifestHash(page) }
            : null;
    }

    // Object-stream id for the i-th gate: "1", "2", … (streams become "chNN.plate.1", "chNN.gate.1", …).
    private static string GateId(int index) => (index + 1).ToString(CultureInfo.InvariantCulture);

    // A stable hash of the whole page — the grid bytes plus every feature tile — so chapter.bound can pin the
    // map and a replay can prove it regenerated identically. Canonical, culture-invariant, SHA-256.
    private static string ComputeManifestHash(Page page)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"ch{page.Chapter};{page.Grid.Width}x{page.Grid.Height};");
        for (var y = 0; y < page.Grid.Height; y++)
        {
            for (var x = 0; x < page.Grid.Width; x++)
                sb.Append(page.Grid[x, y] == Cell.Floor ? '.' : '#');
        }

        AppendPoint(sb, "entry", page.Entry);
        AppendPoint(sb, "stairs", page.Stairs);
        AppendPoint(sb, "key", page.Lock.KeyTile);
        AppendPoint(sb, "door", page.Lock.DoorTile);
        foreach (var g in page.Gates)
        {
            AppendPoint(sb, $"plate.{g.Id}", g.PlateTile);
            AppendPoint(sb, $"gate.{g.Id}", g.GateTile);
        }

        foreach (var ink in page.Ink)
            AppendPoint(sb, "ink", ink);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash);
    }

    private static void AppendPoint(StringBuilder sb, string label, Point p) =>
        sb.Append(CultureInfo.InvariantCulture, $";{label}={p.X},{p.Y}");
}
