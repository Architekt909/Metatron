using InkAndEcho.Bookbinder;
using InkAndEcho.Engine;
using MetatronGameKit.Rng;

namespace InkAndEcho.Tests;

/*
  The Bookbinder must produce a SOLVABLE, DETERMINISTIC page on every seed. These tests pin the invariants that
  make the chapter a real puzzle (the stairs are sealed until the door and gates open) and the determinism the
  goldens depend on (same seed => byte-identical page). The heavy 1000-seed sweep is a Property test (full
  gate); a lighter connectivity + determinism check runs on every commit.
*/
public sealed class BookbinderTests
{
    // Every seed 1..1000 and every chapter. A page is a pure function of (seed, chapter) and each seed gets its own
    // generator, so the seeds run in parallel and prove what one-at-a-time would; a red run names every failing seed.
    [Trait("Category", "Property")]
    [Fact]
    public void Every_seed_and_chapter_generates_a_valid_solvable_page()
    {
        var failures = Sweep.FailuresOf(Sweep.Seeds(1, 1000), seed =>
        {
            var campaign = new SplitMix64Rng(seed);
            for (var chapter = 1; chapter <= GameRules.Chapters; chapter++)
                AssertInvariants(Bindery.Bind(chapter, campaign), seed);
        });

        failures.Should().BeEmpty();
    }

    [Fact]
    public void A_page_is_valid_and_solvable_across_all_chapters_on_a_pinned_seed()
    {
        var campaign = new SplitMix64Rng(20260713);
        for (var chapter = 1; chapter <= GameRules.Chapters; chapter++)
            AssertInvariants(Bindery.Bind(chapter, campaign), seed: 20260713);
    }

    [Fact]
    public void Same_seed_produces_a_byte_identical_page_twice()
    {
        for (var chapter = 1; chapter <= GameRules.Chapters; chapter++)
        {
            var first = Bindery.Bind(chapter, new SplitMix64Rng(42));
            var second = Bindery.Bind(chapter, new SplitMix64Rng(42));

            // The manifest hash covers the grid AND every feature tile, so equal hashes == byte-identical page.
            second.ManifestHash.Should().Be(first.ManifestHash);
            second.Entry.Should().Be(first.Entry);
            second.Stairs.Should().Be(first.Stairs);
            second.ManifestHash.Should().NotBeEmpty();
        }
    }

    [Fact]
    public void Binding_a_chapter_leaves_the_campaign_generator_as_it_found_it()
    {
        // PageCache binds every chapter from ONE campaign generator and keeps the pages, which is correct only if a
        // bind never advances that generator: otherwise chapter 3 bound after chapters 1 and 2 would be a different
        // page from chapter 3 bound first, and a resumed game would regrow a map the player never walked.
        foreach (var seed in (ulong[])[1, 7, 42, 20260713])
        {
            var shared = new SplitMix64Rng(seed);
            for (var chapter = 1; chapter <= GameRules.Chapters; chapter++)
            {
                Bindery.Bind(chapter, shared).ManifestHash.Should().Be(
                    Bindery.Bind(chapter, new SplitMix64Rng(seed)).ManifestHash,
                    "seed {0}: chapter {1} bound after the chapters before it must be the page a fresh generator binds", seed, chapter);
            }
        }
    }

    [Fact]
    public void Choreography_scales_with_chapter_depth()
    {
        // Later chapters demand more plate/gate choreography (a difficulty ramp); every chapter has >= 1.
        GameRules.GatesInChapter(1).Should().BeGreaterThanOrEqualTo(1);
        GameRules.GatesInChapter(GameRules.Chapters).Should().BeGreaterThan(GameRules.GatesInChapter(1));

        Bindery.Bind(GameRules.Chapters, new SplitMix64Rng(7)).Gates.Count
            .Should().BeGreaterThan(Bindery.Bind(1, new SplitMix64Rng(7)).Gates.Count);
    }

    // Each reachability set is computed once and read by every assertion that needs it: the searches are the cost.
    private static void AssertInvariants(Page page, ulong seed)
    {
        var grid = page.Grid;
        var because = $"seed {seed}, chapter {page.Chapter}";

        var barriersClosed = new HashSet<Point> { page.Lock.DoorTile };
        foreach (var g in page.Gates)
            barriersClosed.Add(g.GateTile);

        var allOpen = grid.Reachable(page.Entry);
        var atStart = grid.Reachable(page.Entry, barriersClosed.Contains);

        // (a) With every barrier OPEN, the whole floor is one connected space reachable from the entry.
        allOpen.Count.Should().Be(grid.FloorCells().Count(), because);

        // (c) The stairs are reachable once everything is open...
        allOpen.Should().Contain(page.Stairs, because);

        // (d) ...and UNREACHABLE with the door + gates closed. This is the whole puzzle: no bypass exists.
        atStart.Should().NotContain(page.Stairs, because);

        // (b) The key is reachable with its door still walled (key-before-door), so the chapter is startable.
        grid.Reachable(page.Entry, p => p == page.Lock.DoorTile).Should().Contain(page.Lock.KeyTile, because);

        // Every plate that opens a gate sits in the outer area you can reach at the start (so it is solvable).
        foreach (var g in page.Gates)
            atStart.Should().Contain(g.PlateTile, because);

        // Structural: the right number of gates, and a pinned manifest.
        page.Gates.Count.Should().Be(GameRules.GatesInChapter(page.Chapter), because);
        page.ManifestHash.Should().NotBeEmpty(because);
    }
}
