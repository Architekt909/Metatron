using System.Security.Cryptography;
using InkAndEcho.Cli;
using Metatron.Projections;
using Metatron.Sqlite;

namespace InkAndEcho.Tests;

/*
  THE CRASH HINT, as a function. A hint printed for every failure - "the save may be missing, not an Ink & Echo book,
  or encrypted with a different key" - would be false for a locked file, a full disk, a torn vault, a truncated history
  or the sample's own invariant failures, and sends a reporter hunting a key problem that does not exist. So each
  family of fault gets its own words, and only the key family mentions keys.

  These hand-build the exception, which is honest only where the type IS what reaches the boundary: the BCL's own I/O
  exceptions and the library's public exception types. How the library reports a file it cannot open is asserted
  through the verb, on real files, in CrashHintThroughTheVerbTests. Pure: no console, no disk.
*/
public sealed class CrashHintTests
{
    public static TheoryData<string, Exception, string> EveryFamily => new()
    {
        { "missing file", new FileNotFoundException("gone", "book.db"), "no book at that path" },
        { "missing folder", new DirectoryNotFoundException("gone"), "no book at that path" },
        { "no permission", new UnauthorizedAccessException("denied"), "no permission to read or write there" },
        { "locked file or full disk", new IOException("in use"), "another program may hold it, or the disk may be full" },
        { "wrong key at decrypt", new CryptographicException("tag mismatch"), "encrypted with a different key" },
        { "any other storage-engine refusal", new Microsoft.Data.Sqlite.SqliteException("disk I/O error", 10), "the storage engine refused the book" },
        {
            "truncated history",
            new TruncatedHistoryException("ink-and-echo.campaign", requestedSequence: 1, firstRetainedSequence: 40, "truncated below 40"),
            "history has been truncated below the point being read"
        },
        { "torn vault", new IncompleteRestoreException("the replica came up below the recorded head"), "the vault copy is incomplete" },
    };

    [Theory]
    [MemberData(nameof(EveryFamily))]
    public void Each_fault_family_gets_its_own_words_and_only_the_key_family_mentions_keys(string family, Exception fault, string words)
    {
        var hint = InkAndEchoCli.HintFor(fault);

        hint.Should().NotBeNull("a {0} is a fault the player can act on, so it carries a hint", family);
        hint.Should().Contain(words, "the hint for a {0} must say what that fault is", family);
        if (fault is not CryptographicException)
            hint.Should().NotContain("key", "nothing about a {0} implicates the book's keys", family);
    }

    [Fact]
    public void An_unexpected_fault_gets_no_hint_rather_than_a_guess()
    {
        InkAndEchoCli.HintFor(new InvalidOperationException("an invariant the sample checks"))
            .Should().BeNull("the message above the hint is all that is honestly known about an unexpected fault");
    }
}
