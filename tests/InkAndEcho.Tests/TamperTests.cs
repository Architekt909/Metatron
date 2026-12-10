using InkAndEcho.Composition;
using MetatronGameKit.Cli;
using MetatronGameKit.Composition;

namespace InkAndEcho.Tests;

/*
  The boot Oath, and the tamper-evident chain behind it. A save is not merely encrypted — it is a hash chain,
  so editing one event's payload behind the game's back (a SECOND connection holding the at-rest password,
  bypassing every append path so no new chain hash is written) is DETECTED on the next boot: the Oath names the
  exact diverging sequence and the game REFUSES to play a doctored book (exit 3) rather than silently trusting
  it. This is the fail-closed beat — "This is not the book you wrote."
*/
// Outside the console collection: `play --quiet` on a keystore the test hands in writes to no Console stream.
public sealed class TamperTests
{
    [Fact]
    [Trait("Category", "Release")] // 13 s on the Mac, suite of 2026-11-09
    public async Task A_doctored_save_is_named_and_refused_on_boot()
    {
        using var temp = new TempDir();
        var db = temp.PathTo("book.db");
        var keys = TestKeys.RevocableChoice();
        (await PlayVerb.RunAsync(keys, "play", db, "--seed", "8", "--auto", "--quiet")).Should().Be(ExitCodes.Ok);

        // Forge one event's payload — the shared shape, so this test and the inspect regression damage a book the
        // same way (see DamagedBook in TestSupport.cs for why that mattered).
        const long forgedSequence = 5;
        DamagedBook.ForgePayload(db, forgedSequence, keys.Provider);

        // The boot Oath detects the divergence and NAMES the sequence (VerifyIntegrity under the hood).
        using (var store = StoreComposition.Open(db, keys.Provider, DeterministicProfile.NewClock(), DeterministicProfile.NewIds()))
        {
            var oath = BootOath.Verify(store);
            oath.Intact.Should().BeFalse("a forged payload breaks the tamper-evident chain");
            oath.DivergenceSequence.Should().Be(forgedSequence, "the Oath names the exact diverging line");
        }

        // The game refuses to play it — exit 3 (Divergence), the same code `metatron verify` uses on divergence.
        (await PlayVerb.RunAsync(keys, "play", db, "--auto", "--quiet")).Should().Be(ExitCodes.Divergence);
    }
}
