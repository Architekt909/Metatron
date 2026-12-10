using InkAndEcho.Cli;
using InkAndEcho.Rendering;
using MetatronGameKit.Cli;
using MetatronGameKit.Composition;

namespace InkAndEcho.Tests;

/*
  What `play --rite` SAYS: the warning where the Rite cannot be delivered, and the refusal of a --rite nobody can act
  on. In the console collection: both read what the verb prints (see ConsoleCapture). The books are recorded side by
  side with every other book the console collection reads (ConsoleBooks).
*/
[Collection(ConsoleCapture.Collection)]
public sealed class RiteWarningTests(ConsoleBooks shelves)
{
    private readonly RiteWarningBooks _books = shelves.RiteWarning;

    [Fact]
    public async Task Without_a_destroyable_key_the_rite_says_so()
    {
        // THE ONE THAT MATTERS MOST. On the unprotected-file fallback the engine's revoke branch is never wired, so
        // a requested Rite appends a plain walk-away: the viewer would watch a different ending than the one
        // advertised. So the verb must print the warning, and this drives the verb, not the function that words it:
        // deleting the call site in `play` fails here. Both keystores are handed in, so every machine checks both
        // branches whatever its own keystore can do. The warning is spoken at boot, before the fold, so it is read from a
        // relaunch of a finished seed-8 book: the same call site, without watching a whole campaign's timed beats.
        _books.Fallback.Revocable.Should().BeFalse("the premise: this is the keystore that cannot destroy a key");

        var withoutKey = await PlayRiteAsync(_books.PathOf("fallback"), _books.Fallback);
        withoutKey.Should().Contain(FlavorBank.RiteUnavailable, "advertising the Rite and delivering a walk-away is"
            + " the one outcome worse than not offering it");

        var withKey = await PlayRiteAsync(_books.PathOf("revocable"), _books.Revocable);
        withKey.Should().NotContain(FlavorBank.RiteUnavailable,
            "a machine with a real keystore gets the real thing and needs no warning");

        // The branches that print nothing, at the function the verb calls.
        PlayCommand.RiteWarning(rite: false, revocable: false, quiet: false)
            .Should().BeNull("nobody asked for the Rite here");
        PlayCommand.RiteWarning(rite: true, revocable: false, quiet: true)
            .Should().BeNull("--quiet prints no prose at all; the machine-readable paths must stay machine-readable");
    }

    [Fact]
    public async Task The_rite_flag_without_auto_is_a_usage_error()
    {
        // `play --rite` on its own would read the flag and change nothing, because the Rite is a CHOICE at the
        // final page - the bot makes it under --auto, and a human makes it by pressing 'r'. A flag that silently does
        // nothing looks like the game ignoring an instruction, which is the whole reason this sample refuses unknown
        // flags in the first place.
        using var temp = new TempDir();
        var (exit, _, errors) = await ConsoleCapture.RunAsync(["play", temp.PathTo("book.db"), "--rite", "--quiet"]);

        exit.Should().Be(ExitCodes.Usage, "a flag the verb cannot act on is refused, not ignored");
        errors.Should().Contain("--rite tells the BOT which ending to take");
    }

    // `play --auto --rite` on the given keystore, relaunching a finished book; returns what the relaunch printed.
    private static async Task<string> PlayRiteAsync(string db, KeystoreSelector.KeystoreChoice keystore)
    {
        var (exit, output, _) = await ConsoleCapture.RunAsync(
            () => PlayVerb.RunAsync(keystore, "play", db, "--auto", "--rite"));
        exit.Should().Be(ExitCodes.Ok);
        return output;
    }
}

// A finished seed-8 book on each keystore kind, recorded quietly side by side.
public sealed class RiteWarningBooks : Bookshelf
{
    public RiteWarningBooks()
    {
        Fallback = TestKeys.FallbackChoice(PathOf("fallback") + ".fallback-keys");
        Add("fallback", db => Played(args => PlayVerb.RunAsync(Fallback, args), db, 8));
        Add("revocable", db => Played(args => PlayVerb.RunAsync(Revocable, args), db, 8));
    }

    internal KeystoreSelector.KeystoreChoice Fallback { get; }

    internal KeystoreSelector.KeystoreChoice Revocable { get; } = TestKeys.RevocableChoice();
}
