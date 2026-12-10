using MetatronGameKit.Rng;

namespace InkAndEcho.Bookbinder;

/*
  PageCache — every chapter's page for one campaign, regrown from the campaign seed on first use and then kept.

  The map is never stored, only regrown, and a page is a pure function of (seed, chapter): Bindery.Bind derives the
  chapter's generator from the seed the campaign generator was constructed with and never advances it, so one fresh
  generator serves every chapter and a cached page can never disagree with the map the player walked.
*/
internal sealed class PageCache(ulong seed)
{
    private readonly SplitMix64Rng _campaign = new(seed);
    private readonly Dictionary<int, Page> _pages = [];

    internal Page For(int chapter)
    {
        if (!_pages.TryGetValue(chapter, out var page))
        {
            page = Bindery.Bind(chapter, _campaign);
            _pages[chapter] = page;
        }

        return page;
    }
}
