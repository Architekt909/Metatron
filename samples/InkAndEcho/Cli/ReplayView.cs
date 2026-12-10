using InkAndEcho.Bookbinder;
using InkAndEcho.Projection;

namespace InkAndEcho.Cli;

// The map for a rebuilt past state, for the verbs that draw one (replay and inspect). One instance per book:
// every state it is asked about is folded from the same log, so they all carry the same seed.
internal sealed class ReplayView
{
    private PageCache? _pages;

    internal Page PageFor(CampaignState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        // A state folded before chapter.entered (for example `inspect book.db 1`, which holds only run.started)
        // is in chapter 0; it is drawn on chapter 1's map, the page the run opens on.
        var chapter = state.Scribe.Chapter == 0 ? 1 : state.Scribe.Chapter;
        _pages ??= new PageCache(state.Seed);
        return _pages.For(chapter);
    }
}
