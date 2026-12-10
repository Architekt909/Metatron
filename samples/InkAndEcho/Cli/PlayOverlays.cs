using InkAndEcho.Projection;
using InkAndEcho.Rendering;
using MetatronGameKit.Cli;
using MetatronGameKit.Terminal;

namespace InkAndEcho.Cli;

// What one key did in the play loop's overlay step.
internal enum OverlayResult
{
    NotAnOverlay, // not an overlay key; Handle read nothing and drew nothing
    Shown, // an overlay was drawn; a key from the source, or the source's end, closed it
    NoKeyboard, // an overlay key with no key source; nothing drawn, nothing read
    Quiet, // an overlay key under --quiet, which draws no screen; nothing drawn, nothing read
    AtlasNotLit, // the atlas key before the atlas is owned; nothing drawn, nothing read
}

/*
  PlayOverlays: the two screens a key opens over the page in play: the in-play help card and the atlas (the
  Cartographer's Lens). Handle takes no engine and no store, so an overlay key spends no turn and writes nothing to the
  log. It reads keys only from `keys`; with none, or under --quiet, it draws nothing and reads nothing.
*/
internal static class PlayOverlays
{
    private enum Overlay
    {
        None,
        Help,
        Atlas,
    }

    // Whether this key opens an overlay, in either case.
    internal static bool IsOverlayKey(char key) => Which(key) != Overlay.None;

    // Draw the overlay `key` opens and read its closing keys from `keys`. The help card closes on any one key. The atlas
    // opens on the scribe's chapter; n and p turn its page within the chapters reached, and any other key closes it.
    internal static OverlayResult Handle(
        char key, TextWriter output, IInputSource? keys, Func<CartographerLens?> atlasNow, CampaignState state, TerminalProfile profile)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(atlasNow);
        ArgumentNullException.ThrowIfNull(state);

        var overlay = Which(key);
        if (overlay == Overlay.None)
            return OverlayResult.NotAnOverlay;
        if (keys is null)
            return OverlayResult.NoKeyboard;
        if (profile.Quiet)
            return OverlayResult.Quiet; // the loop draws no page under --quiet, so nothing would cover an overlay

        if (overlay == Overlay.Help)
        {
            Draw(output, HowToPlay.Lines(CardKind.InPlay, profile.UseColor), profile);
            keys.Next();
            return OverlayResult.Shown;
        }

        var atlas = atlasNow();
        if (atlas is null)
            return OverlayResult.AtlasNotLit;

        PageThrough(output, keys, atlas, state, profile);
        return OverlayResult.Shown;
    }

    private static Overlay Which(char key)
    {
        var lower = char.ToLowerInvariant(key);
        return lower == PageRenderer.HelpKeyName[0] ? Overlay.Help
            : lower == PageRenderer.AtlasKeyName[0] ? Overlay.Atlas
            : Overlay.None;
    }

    // The atlas pager. A key source at its end (a scripted one) closes the atlas like any other key.
    private static void PageThrough(TextWriter output, IInputSource keys, CartographerLens atlas, CampaignState state, TerminalProfile profile)
    {
        var chapter = state.Scribe.Chapter;
        while (true)
        {
            Draw(output, AtlasOverlay.Lines(atlas, state, chapter, profile.UseColor), profile);
            var turned = keys.Next() is { } pressed ? char.ToLowerInvariant(pressed.Char) : '\0';
            if (turned == 'n' && AtlasOverlay.HasNextPage(chapter, state))
                chapter++;
            else if (turned == 'p' && AtlasOverlay.HasPreviousPage(chapter))
                chapter--;
            else
                return;
        }
    }

    // A full-screen overlay: cleared first where the profile clears, then the lines.
    private static void Draw(TextWriter output, IReadOnlyList<string> lines, TerminalProfile profile)
    {
        if (profile.ClearScreen)
            output.Write(Ansi.ClearScreen);
        foreach (var line in lines)
            output.WriteLine(line);
    }
}
